using System.Net;
using System.Text.RegularExpressions;
using EventPass.Core;
using EventPass.Core.Entities;
using EventPass.Core.Models;
using EventPass.Core.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EventPass.Tests;

public sealed class CaptureLoggerProvider : ILoggerProvider
{
    public List<string> Messages { get; } = new();
    public ILogger CreateLogger(string categoryName) => new L(this, categoryName);
    public void Dispose() { }
    private sealed class L(CaptureLoggerProvider p, string cat) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (p.Messages) p.Messages.Add($"{cat}: {formatter(state, exception)}");
        }
    }
    public string[] Snapshot() { lock (Messages) return Messages.ToArray(); }
}

/// <summary>Hosts the real app against a temporary SQLite file that is deleted on dispose.</summary>
public class EventPassFactory : WebApplicationFactory<Program>
{
    public const string StrongPassword = "Str0ng!Passw0rd#1";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"eventpass-web-{Guid.NewGuid():N}.db");
    public CaptureLoggerProvider Logs { get; } = new();
    public string Environment { get; init; } = "Development";
    public string? SeedPassword { get; init; }
    public string? HttpsPort { get; init; }
    /// <summary>Signing key for scanner JWTs; tests mint their own tokens with it. Null = leave unset.</summary>
    public string? JwtKey { get; init; } = TestJwtKey;
    public const string TestJwtKey = "test-only-signing-key-0123456789-abcdefghijklmnop";
    public int LoginLimit { get; init; } = 100000;
    public int CheckInLimit { get; init; } = 100000;
    public int RegisterLimit { get; init; } = 100000;
    /// <summary>Tests apply migrations automatically (as Development does). false = the Production default.</summary>
    public bool AutoMigrate { get; init; } = true;
    /// <summary>Host filter; null leaves the app's own configuration in force.</summary>
    public string? AllowedHosts { get; init; } = "*";
    public bool BehindProxy { get; init; }
    public string? KnownProxies { get; init; }
    /// <summary>TestServer has no remote IP; set one so forwarded-header trust can be exercised.</summary>
    public string? RemoteIp { get; init; }
    public Action<IServiceCollection>? ExtraServices { get; init; }
    public string DbPath => _dbPath;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environment);
        builder.UseSetting("EventPass:DbPath", _dbPath);
        // Always set it (empty = "not set") so a developer's user-secrets value cannot leak into tests.
        builder.UseSetting("EventPass:SeedPassword", SeedPassword ?? "");
        if (JwtKey is not null) builder.UseSetting("EventPass:JwtKey", JwtKey);
        builder.UseSetting("EventPass:RateLimit:LoginPerMinute", LoginLimit.ToString());
        builder.UseSetting("EventPass:RateLimit:CheckInPerMinute", CheckInLimit.ToString());
        builder.UseSetting("EventPass:RateLimit:RegisterPerMinute", RegisterLimit.ToString());
        builder.UseSetting("EventPass:AutoMigrate", AutoMigrate ? "true" : "false");
        if (AllowedHosts is not null) builder.UseSetting("AllowedHosts", AllowedHosts);
        if (BehindProxy) builder.UseSetting("EventPass:BehindProxy", "true");
        if (KnownProxies is not null) builder.UseSetting("EventPass:KnownProxies", KnownProxies);
        builder.ConfigureTestServices(s =>
        {
            if (RemoteIp is not null) s.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter>(new RemoteIpFilter(IPAddress.Parse(RemoteIp)));
            ExtraServices?.Invoke(s);
        });
        if (HttpsPort is not null) builder.UseSetting("https_port", HttpsPort);
        builder.ConfigureLogging(l => l.AddProvider(Logs));
    }

    public HttpClient NewClient(Uri? baseAddress = null) => CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false, HandleCookies = true, BaseAddress = baseAddress ?? new Uri("http://localhost")
    });

    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();

    public async Task<AppUser?> FindUserAsync(string email)
    {
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>().FindByEmailAsync(email);
    }

    public async Task<IList<string>> RolesOfAsync(string email)
    {
        using var scope = Services.CreateScope();
        var um = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var u = await um.FindByEmailAsync(email);
        return u is null ? new List<string>() : await um.GetRolesAsync(u);
    }

    /// <summary>Creates a user straight through UserManager (no HTTP) and returns its id.</summary>
    public async Task<string> CreateUserAsync(string email, string role, string? organiserId = null, string password = StrongPassword, string? firstName = null)
    {
        using var scope = Services.CreateScope();
        var um = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var u = new AppUser { UserName = email, Email = email, EmailConfirmed = true, OrganiserId = organiserId, FirstName = firstName };
        var r = await um.CreateAsync(u, password);
        Assert.True(r.Succeeded, string.Join(",", r.Errors.Select(e => e.Code)));
        await um.AddToRoleAsync(u, role);
        return u.Id;
    }

    public async Task<Event> CreateEventAsync(string organiserId, string name, bool publish, TimeSpan? startsIn = null, TimeSpan? length = null)
    {
        var start = DateTime.UtcNow.Add(startsIn ?? TimeSpan.FromDays(10));
        start = new DateTime(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0);
        var cat = Service<CatalogService>();
        var ev = await cat.CreateEventAsync(organiserId, new EventForm
        {
            Name = name, Venue = "Hall", Description = "d", TimeZoneId = "UTC",
            StartLocal = start, EndLocal = start.Add(length ?? TimeSpan.FromHours(2))
        });
        if (publish) await cat.SetPublishedAsync(organiserId, ev.Id, true);
        return ev;
    }

    public async Task<T> WithDbAsync<T>(Func<EventPassDbContext, Task<T>> f)
    {
        var factory = Service<IDbContextFactory<EventPassDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        return await f(db);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            if (File.Exists(f)) File.Delete(f);
    }
}

internal sealed class RemoteIpFilter(IPAddress ip) : Microsoft.AspNetCore.Hosting.IStartupFilter
{
    public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
    {
        app.Use((ctx, n) => { ctx.Connection.RemoteIpAddress = ip; return n(ctx); });
        next(app);
    };
}

public static class HttpExtensions
{
    private static readonly Regex Token = new("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"", RegexOptions.Compiled);

    public static async Task<string> TokenFromAsync(this HttpClient c, string path)
    {
        var html = await c.GetStringAsync(path);
        var m = Token.Match(html);
        Assert.True(m.Success, $"no antiforgery token on {path}");
        return WebUtility.HtmlDecode(m.Groups[1].Value);
    }

    /// <summary>GETs the form page for its antiforgery token (and cookie), then POSTs the fields with that token.</summary>
    public static async Task<HttpResponseMessage> PostFormAsync(this HttpClient c, string path, Dictionary<string, string> fields, string? tokenPage = null)
    {
        var token = await c.TokenFromAsync(tokenPage ?? path);
        var all = new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = token };
        return await c.PostAsync(path, new FormUrlEncodedContent(all));
    }

    public static async Task<HttpClient> LoginAsync(this EventPassFactory f, string email, string password = EventPassFactory.StrongPassword)
    {
        var c = f.NewClient();
        var r = await c.PostFormAsync("/account/login", new() { ["Email"] = email, ["Password"] = password }, "/account/login");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        return c;
    }

    public static Dictionary<string, string> EventFields(string name, string start, string end, string tz = "UTC") => new()
    {
        ["Name"] = name, ["Venue"] = "Hall", ["Description"] = "desc", ["TimeZoneId"] = tz, ["StartLocal"] = start, ["EndLocal"] = end
    };
}
