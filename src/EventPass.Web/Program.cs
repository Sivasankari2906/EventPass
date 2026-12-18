using EventPass.Core;
using EventPass.Core.Entities;
using EventPass.Core.Services;
using EventPass.Web.Infrastructure;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var isDev = builder.Environment.IsDevelopment();

builder.Services.Configure<RouteOptions>(o => o.ConstraintMap["slug"] = typeof(SlugRouteConstraint));
builder.Services.AddControllersWithViews(o =>
{
    // Every unsafe-method action (POST/PUT/PATCH/DELETE) requires a valid antiforgery token.
    o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
});
builder.Services.AddAntiforgery(o =>
{
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = isDev ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
});

var dbPath = builder.Configuration["EventPass:DbPath"] ?? Path.Combine(AppContext.BaseDirectory, "eventpass.db");
var cs = new SqliteConnectionStringBuilder { DataSource = dbPath, DefaultTimeout = 30 }.ToString();
builder.Services.AddDbContextFactory<EventPassDbContext>(o => o.UseSqlite(cs));
// Identity's stores need a scoped DbContext; build it from the same factory.
builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<EventPassDbContext>>().CreateDbContext());
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TicketingService>();
builder.Services.AddSingleton<CatalogService>();
builder.Services.AddSingleton<OrderQueryService>();

// Scanner JWT: key from EventPass:JwtKey; throws here (before the host starts) outside Development when missing.
var jwt = JwtSettings.Resolve(builder.Configuration, isDev);
builder.Services.AddSingleton(jwt);
builder.Services.AddAuthentication().AddJwtBearer(JwtSettings.Scheme, o =>
{
    o.MapInboundClaims = false;
    o.RequireHttpsMetadata = !isDev;
    o.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true, ValidIssuer = JwtSettings.Issuer,
        ValidateAudience = true, ValidAudience = JwtSettings.Audience,
        ValidateLifetime = true, RequireExpirationTime = true, RequireSignedTokens = true,
        ValidateIssuerSigningKey = true, IssuerSigningKey = jwt.Key,
        ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
        ClockSkew = JwtSettings.ClockSkew,
        NameClaimType = "sub", RoleClaimType = "role"
    };
    // The token is only a short-lived pass: on every call re-read the account. A disabled (locked out) or deleted
    // account, or one whose role no longer matches the token's role claim, is rejected immediately.
    o.Events = new JwtBearerEvents
    {
        OnTokenValidated = async ctx =>
        {
            var users = ctx.HttpContext.RequestServices.GetRequiredService<UserManager<AppUser>>();
            var id = ctx.Principal?.FindFirstValue("sub");
            var role = ctx.Principal?.FindFirstValue("role");
            var user = string.IsNullOrEmpty(id) ? null : await users.FindByIdAsync(id);
            if (user is null || string.IsNullOrEmpty(role) || await users.IsLockedOutAsync(user) || !await users.IsInRoleAsync(user, role))
                ctx.Fail("account disabled or role changed");
        }
    };
});

// Built-in rate limiter, per client IP (fixed window, 429 when exceeded). Limits are configurable.
var loginLimit = builder.Configuration.GetValue("EventPass:RateLimit:LoginPerMinute", 10);
var checkInLimit = builder.Configuration.GetValue("EventPass:RateLimit:CheckInPerMinute", 120);
var registerLimit = builder.Configuration.GetValue("EventPass:RateLimit:RegisterPerMinute", 5);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    RateLimitPartition<string> ByIp(HttpContext c, int limit) => RateLimitPartition.GetFixedWindowLimiter(
        c.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    o.AddPolicy("login", c => ByIp(c, loginLimit));
    o.AddPolicy("register", c => ByIp(c, registerLimit));
    o.AddPolicy("checkin", c => ByIp(c, checkInLimit));
});
builder.Services.AddScoped<OrganiserAuditFilter>();
builder.Services.AddScoped<DummyPasswordHash>();

// Forwarded headers (X-Forwarded-For / -Proto) are honoured ONLY when EventPass__BehindProxy=true, and only from the
// proxies listed in EventPass__KnownProxies (comma-separated IPs). Without a list, ASP.NET's default applies: loopback only.
var behindProxy = builder.Configuration.GetValue("EventPass:BehindProxy", false);
if (behindProxy)
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.ForwardLimit = 1;
        var proxies = (builder.Configuration["EventPass:KnownProxies"] ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (proxies.Length > 0)
        {
            o.KnownProxies.Clear();
            o.KnownIPNetworks.Clear();
            foreach (var p in proxies)
                o.KnownProxies.Add(System.Net.IPAddress.TryParse(p, out var ip) ? ip : throw new InvalidOperationException("EventPass:KnownProxies contains an invalid IP address."));
        }
    });
}

builder.Services.AddIdentity<AppUser, IdentityRole>(o =>
    {
        o.Password.RequiredLength = 12;
        o.Password.RequireDigit = true;
        o.Password.RequireLowercase = true;
        o.Password.RequireUppercase = true;
        o.Password.RequireNonAlphanumeric = true;
        o.Password.RequiredUniqueChars = 5;
        o.Lockout.AllowedForNewUsers = true;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        o.User.RequireUniqueEmail = true;
    })
    .AddEntityFrameworkStores<EventPassDbContext>()
    .AddDefaultTokenProviders();

builder.Services.ConfigureApplicationCookie(o =>
{
    o.LoginPath = "/account/login";
    o.LogoutPath = "/account/logout";
    o.AccessDeniedPath = "/account/accessdenied";
    o.Cookie.Name = "EventPass.Auth";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Lax;
    o.Cookie.SecurePolicy = isDev ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    o.SlidingExpiration = true;
    o.ExpireTimeSpan = TimeSpan.FromHours(8);
});
// A disabled account's cookie is invalidated by a new security stamp; re-check the stamp every minute instead of every 30.
builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromMinutes(1));

var app = builder.Build();

// Schema: EF Core migrations. They run automatically in Development (and in the tests), and in any other environment
// only when EventPass__AutoMigrate=true. Otherwise nothing is created: the app only reports what is missing.
var autoMigrate = isDev || builder.Configuration.GetValue("EventPass:AutoMigrate", false);
await using (var scope = app.Services.CreateAsyncScope())
{
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<EventPassDbContext>>();
    var schemaReady = true;
    if (autoMigrate) await EventPassDbContext.InitializeAsync(factory);
    else
    {
        var (exists, pending) = await EventPassDbContext.MigrationStateAsync(factory, dbPath);
        schemaReady = exists && pending == 0;
        if (!schemaReady)
            app.Logger.LogError("Database is not migrated ({State}). Set EventPass__AutoMigrate=true for the first start or run 'dotnet ef database update'. No table was created.",
                exists ? pending + " migration(s) pending" : "file does not exist");
    }
    if (schemaReady)
    {
        await Roles_.EnsureRolesAsync(scope.ServiceProvider);
        if (app.Environment.IsDevelopment())
            await DevSeed.RunAsync(scope.ServiceProvider, app.Configuration, app.Logger);
    }
}

if (behindProxy) app.UseForwardedHeaders(); // first, so scheme, client IP (rate limits) and redirects see the real values
app.UseSecurityHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error");
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

// ---- minimal JSON API (stage 1; not yet authenticated: see report) ----
app.MapGet("/api/events", async (IDbContextFactory<EventPassDbContext> f) =>
{
    await using var db = await f.CreateDbContextAsync();
    // Published events only: unpublished events must not leak through the API either.
    return await db.Events.AsNoTracking().Where(e => e.IsPublished).OrderBy(e => e.StartsAtUtc).Select(e => new
    {
        e.Id, e.Name, e.Slug, e.StartsAtUtc, e.EndsAtUtc,
        TicketTypes = e.TicketTypes.Select(t => new { t.Id, t.Name, Remaining = t.Capacity - t.Sold }).ToList()
    }).ToListAsync();
});

// /api/orders (anonymous demo order creation) was removed in stage 2B: purchases go through the authenticated checkout.
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

// Scanner API: Bearer JWT only (cookies are ignored here, so it is not CSRF-able), role DoorStaff or Organiser,
// and the event must belong to the caller's organisation.
app.MapPost("/api/checkin", async (CheckInRequest req, ClaimsPrincipal user, TicketingService svc, OrderQueryService queries, CatalogService catalog) =>
{
    var userId = user.FindFirstValue("sub");
    if (string.IsNullOrEmpty(userId)) return Results.Json(new { error = "forbidden" }, statusCode: 403);
    var allowed = user.IsInRole(Roles.Organiser)
        ? await catalog.GetOwnEventAsync(userId, req.EventId) is not null
        : user.IsInRole(Roles.DoorStaff) && await catalog.DoorStaffMayScanAsync(userId, req.EventId);
    if (!allowed) return Results.Json(new { error = "forbidden" }, statusCode: 403);

    var r = await svc.CheckInInWindowAsync(req.PublicId, req.EventId);
    var info = await queries.GetScanInfoAsync(req.PublicId, req.EventId);
    var code = r switch
    {
        CheckInResult.Ok => "OK", CheckInResult.AlreadyUsed => "ALREADY_USED", CheckInResult.WrongEvent => "WRONG_EVENT",
        CheckInResult.Refunded => "REFUNDED", CheckInResult.EventEnded => "EVENT_ENDED", CheckInResult.NotStarted => "NOT_STARTED",
        _ => "INVALID"
    };
    return Results.Json(new
    {
        result = code, ticketType = info.TicketTypeName, firstName = info.FirstName, checkedIn = info.CheckedIn, total = info.Total
    }, statusCode: r == CheckInResult.Ok ? 200 : 409);
}).RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtSettings.Scheme, Roles = "DoorStaff,Organiser" })
  .RequireRateLimiting("checkin");

app.Run();

public record CheckInRequest(string? PublicId, int EventId);

public partial class Program { }
