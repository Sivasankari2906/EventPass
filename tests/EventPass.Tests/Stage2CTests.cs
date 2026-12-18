using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EventPass.Core.Entities;
using EventPass.Core.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;

namespace EventPass.Tests;

/// <summary>
/// Stage 2C: one regression test (or more) per finding of the independent stage-2A review (/tmp/bD/report.md).
/// Test names start with F&lt;n&gt;_ where n is the finding number.
/// </summary>
public class Stage2CTests : IClassFixture<EventPassFactory>
{
    private readonly EventPassFactory _f;
    public Stage2CTests(EventPassFactory f) => _f = f;

    private static string U(string tag) => $"{tag}-{Guid.NewGuid():N}@example.test";
    private static string Stamp(DateTime d) => d.ToString("yyyy-MM-ddTHH:mm");

    private async Task<(string Id, string Email, HttpClient Client)> OrganiserAsync(string tag = "org")
    {
        var email = U(tag);
        var id = await _f.CreateUserAsync(email, Roles.Organiser);
        return (id, email, await _f.LoginAsync(email));
    }

    private static async Task<string> Body(HttpResponseMessage r) => await r.Content.ReadAsStringAsync();

    private static async Task<(HttpStatusCode Status, string Body)> ScanAsync(HttpClient c, string? token, string? publicId, int eventId)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/checkin")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { publicId, eventId }), Encoding.UTF8, "application/json")
        };
        if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var r = await c.SendAsync(req);
        return (r.StatusCode, await r.Content.ReadAsStringAsync());
    }

    private static async Task<string> TokenViaCookieAsync(HttpClient loggedIn)
    {
        var csrf = await loggedIn.TokenFromAsync("/scan");
        var req = new HttpRequestMessage(HttpMethod.Post, "/scan/token");
        req.Headers.Add("RequestVerificationToken", csrf);
        var r = await loggedIn.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;
    }

    private async Task<(int EventId, int TypeId)> EventWithTypeAsync(string organiserId, string name, bool publish, TimeSpan startsIn, TimeSpan? length = null,
        int capacity = 10, DateTime? salesEndLocal = null)
    {
        var ev = await _f.CreateEventAsync(organiserId, name, publish, startsIn, length);
        var cat = _f.Service<CatalogService>();
        Assert.Equal(TicketTypeOutcome.Ok, await cat.CreateTicketTypeAsync(organiserId, ev.Id, new() { Name = "GA", Price = 5, Capacity = capacity, SalesEndLocal = salesEndLocal }));
        var typeId = await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.EventId == ev.Id).Select(t => t.Id).SingleAsync());
        return (ev.Id, typeId);
    }

    // ---------- #1 anonymous /api/checkin ----------

    [Fact]
    public async Task F1_checkin_needs_a_bearer_token_anonymous_and_cookie_only_get_401()
    {
        var o = await OrganiserAsync("f1");
        var (eventId, _) = await EventWithTypeAsync(o.Id, "F1 " + Guid.NewGuid().ToString("N")[..6], true, TimeSpan.FromMinutes(30));
        var anon = await ScanAsync(_f.NewClient(), null, "AAAAAAAAAAAAAAAAAAAAAA", eventId);
        Assert.Equal(HttpStatusCode.Unauthorized, anon.Status);
        var cookieOnly = await ScanAsync(o.Client, null, "AAAAAAAAAAAAAAAAAAAAAA", eventId);
        Assert.Equal(HttpStatusCode.Unauthorized, cookieOnly.Status);
    }

    // ---------- #2 anonymous /api/orders, no quantity cap ----------

    [Fact]
    public async Task F2_api_orders_is_gone_and_checkout_needs_login_and_caps_the_quantity()
    {
        var o = await OrganiserAsync("f2");
        var (eventId, typeId) = await EventWithTypeAsync(o.Id, "F2 " + Guid.NewGuid().ToString("N")[..6], true, TimeSpan.FromDays(3), capacity: 50);
        var slug = await _f.WithDbAsync(db => db.Events.Where(e => e.Id == eventId).Select(e => e.Slug).SingleAsync());
        var anon = _f.NewClient();
        var r = await anon.PostAsync("/api/orders", new StringContent($"{{\"ticketTypeId\":{typeId},\"quantity\":5}}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);

        var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = Guid.NewGuid().ToString(), [$"qty[{typeId}]"] = "5" });
        var anonCheckout = await anon.PostAsync($"/e/{slug}/checkout", form);
        Assert.True(anonCheckout.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.BadRequest, anonCheckout.StatusCode.ToString());
        if (anonCheckout.StatusCode == HttpStatusCode.Redirect) Assert.Contains("/account/login", anonCheckout.Headers.Location!.OriginalString);

        var attendee = U("f2-att");
        await _f.CreateUserAsync(attendee, Roles.Attendee);
        var c = await _f.LoginAsync(attendee);
        var tooMany = await c.PostFormAsync($"/e/{slug}/checkout", new() { ["key"] = Guid.NewGuid().ToString(), [$"qty[{typeId}]"] = "11" }, $"/e/{slug}");
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.Equal(0, await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.Id == typeId).Select(t => t.Sold).SingleAsync()));
    }

    // ---------- #3 reserve ignores published / ended ----------

    [Fact]
    public async Task F3_reserve_is_refused_for_unpublished_unpublished_later_and_ended_events()
    {
        var o = await OrganiserAsync("f3");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var svc = _f.Service<TicketingService>();

        var draft = await EventWithTypeAsync(o.Id, "F3 draft " + tag, false, TimeSpan.FromDays(3));
        var r1 = await svc.ReserveAndIssueAsync(draft.TypeId, 1);
        Assert.Equal("NotAvailable", r1.Status.ToString());

        var ended = await EventWithTypeAsync(o.Id, "F3 ended " + tag, true, TimeSpan.FromDays(-3), TimeSpan.FromHours(2));
        Assert.Equal("NotAvailable", (await svc.ReserveAndIssueAsync(ended.TypeId, 1)).Status.ToString());

        var live = await EventWithTypeAsync(o.Id, "F3 live " + tag, true, TimeSpan.FromDays(3));
        Assert.Equal(ReserveStatus.Ok, (await svc.ReserveAndIssueAsync(live.TypeId, 1)).Status);
        await _f.Service<CatalogService>().SetPublishedAsync(o.Id, live.EventId, false);
        Assert.Equal("NotAvailable", (await svc.ReserveAndIssueAsync(live.TypeId, 1)).Status.ToString());

        // Nothing was reserved by the refused calls.
        Assert.Equal(0, await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.Id == draft.TypeId || t.Id == ended.TypeId).SumAsync(t => t.Sold)));
        Assert.Equal(1, await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.Id == live.TypeId).Select(t => t.Sold).SingleAsync()));

        // The checkout transaction goes through the same statement.
        var buyer = await _f.CreateUserAsync(U("f3-b"), Roles.Attendee);
        var co = await svc.CheckoutAsync(buyer, Guid.NewGuid(), new[] { (draft.TypeId, 1) });
        Assert.Equal("NotAvailable", co.Status.ToString());
    }

    // ---------- #4 / #5 login enumeration ----------

    private sealed class CountingHasher : IPasswordHasher<AppUser>
    {
        private readonly PasswordHasher<AppUser> _inner = new();
        public int Verifies;
        public string HashPassword(AppUser user, string password) => _inner.HashPassword(user, password);
        public PasswordVerificationResult VerifyHashedPassword(AppUser user, string hashedPassword, string providedPassword)
        {
            Interlocked.Increment(ref Verifies);
            return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    [Fact]
    public async Task F4_unknown_user_login_still_verifies_a_password_hash()
    {
        var hasher = new CountingHasher();
        using var f = new EventPassFactory { ExtraServices = s => { s.RemoveAll<IPasswordHasher<AppUser>>(); s.AddSingleton<IPasswordHasher<AppUser>>(hasher); } };
        var email = U("f4");
        await f.CreateUserAsync(email, Roles.Attendee);
        var c = f.NewClient();

        var before = hasher.Verifies;
        await c.PostFormAsync("/account/login", new() { ["Email"] = email, ["Password"] = "Wrong!Passw0rd#9" });
        var knownCost = hasher.Verifies - before;
        Assert.True(knownCost >= 1);

        before = hasher.Verifies;
        await c.PostFormAsync("/account/login", new() { ["Email"] = U("nobody"), ["Password"] = "Wrong!Passw0rd#9" });
        Assert.Equal(knownCost, hasher.Verifies - before); // same number of hash verifications as for a real user
    }

    [Fact]
    public async Task F5_wrong_password_unknown_user_and_lockout_all_show_the_same_message()
    {
        var email = U("f5");
        await _f.CreateUserAsync(email, Roles.Attendee);
        var c = _f.NewClient();
        const string generic = "Invalid e-mail or password.";

        var wrong = await Body(await c.PostFormAsync("/account/login", new() { ["Email"] = email, ["Password"] = "Wrong!Passw0rd#9" }));
        var unknown = await Body(await c.PostFormAsync("/account/login", new() { ["Email"] = U("nobody"), ["Password"] = "Wrong!Passw0rd#9" }));
        Assert.Contains(generic, wrong);
        Assert.Contains(generic, unknown);

        for (var i = 0; i < 6; i++) await c.PostFormAsync("/account/login", new() { ["Email"] = email, ["Password"] = "Wrong!Passw0rd#9" });
        // Locked now: even the right password is refused, with the same generic text.
        var locked = await c.PostFormAsync("/account/login", new() { ["Email"] = email, ["Password"] = EventPassFactory.StrongPassword });
        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
        var lockedBody = await Body(locked);
        Assert.Contains(generic, lockedBody);
        Assert.DoesNotContain("locked", lockedBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("too many", lockedBody, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- #6 duplicate e-mail message kept, register rate limited ----------

    [Fact]
    public async Task F6_duplicate_email_message_is_kept_and_register_is_rate_limited_per_ip()
    {
        var email = U("f6");
        var fields = new Dictionary<string, string>
        {
            ["Email"] = email, ["Password"] = EventPassFactory.StrongPassword, ["ConfirmPassword"] = EventPassFactory.StrongPassword, ["AccountType"] = "Attendee"
        };
        Assert.Equal(HttpStatusCode.Redirect, (await _f.NewClient().PostFormAsync("/account/register", fields)).StatusCode);
        var dup = await _f.NewClient().PostFormAsync("/account/register", fields);
        Assert.Equal(HttpStatusCode.OK, dup.StatusCode);
        Assert.Contains("already taken", await Body(dup)); // accepted, documented trade-off (see report)

        using var limited = new EventPassFactory { RegisterLimit = 3 };
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            var r = await limited.NewClient().PostFormAsync("/account/register", new()
            {
                ["Email"] = U("f6-" + i), ["Password"] = EventPassFactory.StrongPassword, ["ConfirmPassword"] = EventPassFactory.StrongPassword, ["AccountType"] = "Attendee"
            });
            codes.Add(r.StatusCode);
        }
        Assert.Equal(new[] { HttpStatusCode.Redirect, HttpStatusCode.Redirect, HttpStatusCode.Redirect, HttpStatusCode.TooManyRequests }, codes);
    }

    // ---------- #7 migrations ----------

    private static List<string> TablesOf(string path)
    {
        if (!File.Exists(path)) return new();
        using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    private static string JournalMode(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode";
        return (string)cmd.ExecuteScalar()!;
    }

    private static readonly string[] AllTables =
        { "AspNetUsers", "AspNetRoles", "AspNetUserRoles", "Events", "TicketTypes", "Orders", "Tickets", "__EFMigrationsHistory" };

    [Fact]
    public async Task F7_fresh_database_gets_every_table_through_migrations_in_production_when_the_flag_is_on()
    {
        using var f = new EventPassFactory { Environment = "Production", HttpsPort = "443", AutoMigrate = true };
        await f.NewClient(new Uri("https://localhost")).GetAsync("/health");
        var tables = TablesOf(f.DbPath);
        foreach (var t in AllTables) Assert.Contains(t, tables);
        Assert.Equal("wal", JournalMode(f.DbPath));
    }

    [Fact]
    public async Task F7_production_start_without_the_flag_creates_no_tables()
    {
        using var f = new EventPassFactory { Environment = "Production", HttpsPort = "443", AutoMigrate = false };
        var r = await f.NewClient(new Uri("https://localhost")).GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Empty(TablesOf(f.DbPath));
    }

    [Fact]
    public async Task F7_development_migrates_automatically_even_without_the_flag()
    {
        using var f = new EventPassFactory { AutoMigrate = false };
        await f.NewClient().GetAsync("/health");
        foreach (var t in AllTables) Assert.Contains(t, TablesOf(f.DbPath));
    }

    // ---------- #8 forwarded headers ----------

    private static async Task<HttpResponseMessage> RegisterPageOverHttpWithProxyHeaderAsync(EventPassFactory f)
    {
        var c = f.NewClient(new Uri("http://localhost"));
        c.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        return await c.GetAsync("/account/register");
    }

    [Fact]
    public async Task F8_behind_proxy_a_form_page_works_over_http_with_the_forwarded_proto_header()
    {
        using var f = new EventPassFactory { Environment = "Production", BehindProxy = true, KnownProxies = "127.0.0.1", RemoteIp = "127.0.0.1" };
        var r = await RegisterPageOverHttpWithProxyHeaderAsync(f);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("__RequestVerificationToken", await Body(r));
    }

    [Fact]
    public async Task F8_the_header_is_ignored_without_the_flag_and_from_an_untrusted_sender()
    {
        using (var off = new EventPassFactory { Environment = "Production", RemoteIp = "127.0.0.1" })
            Assert.Equal(HttpStatusCode.InternalServerError, (await RegisterPageOverHttpWithProxyHeaderAsync(off)).StatusCode);
        using (var untrusted = new EventPassFactory { Environment = "Production", BehindProxy = true, KnownProxies = "127.0.0.1", RemoteIp = "10.9.8.7" })
            Assert.Equal(HttpStatusCode.InternalServerError, (await RegisterPageOverHttpWithProxyHeaderAsync(untrusted)).StatusCode);
    }

    // ---------- #9 /error for every method ----------

    private sealed class ThrowOnHeaderFilter : IActionFilter
    {
        public void OnActionExecuting(ActionExecutingContext context)
        {
            if (context.HttpContext.Request.Path != "/error" && context.HttpContext.Request.Headers.ContainsKey("X-Test-Throw")) throw new InvalidOperationException("boom (test)");
        }
        public void OnActionExecuted(ActionExecutedContext context) { }
    }

    [Fact]
    public async Task F9_an_exception_on_a_POST_shows_the_error_page_not_an_empty_405()
    {
        using var f = new EventPassFactory
        {
            Environment = "Production", HttpsPort = "443",
            ExtraServices = s => s.Configure<MvcOptions>(o => o.Filters.Add(new ThrowOnHeaderFilter()))
        };
        var c = f.NewClient(new Uri("https://localhost"));
        var token = await c.TokenFromAsync("/account/login");
        var req = new HttpRequestMessage(HttpMethod.Post, "/account/login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            { ["Email"] = "a@b.test", ["Password"] = "x", ["__RequestVerificationToken"] = token })
        };
        req.Headers.Add("X-Test-Throw", "1");
        var r = await c.SendAsync(req);
        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        var body = await Body(r);
        Assert.Contains("Something went wrong", body);
        Assert.DoesNotContain("boom", body);

        var get = new HttpRequestMessage(HttpMethod.Get, "/account/login");
        get.Headers.Add("X-Test-Throw", "1");
        var g = await c.SendAsync(get);
        Assert.Equal(HttpStatusCode.InternalServerError, g.StatusCode);
        Assert.Contains("Something went wrong", await Body(g));
    }

    // ---------- #10 event end vs ticket sales end ----------

    [Fact]
    public async Task F10_shortening_an_event_below_a_ticket_types_sales_end_is_rejected()
    {
        var o = await OrganiserAsync("f10");
        var name = "F10 " + Guid.NewGuid().ToString("N")[..6];
        var ev = await _f.CreateEventAsync(o.Id, name, true, TimeSpan.FromDays(10), TimeSpan.FromHours(4));
        var salesEnd = ev.StartsAtUtc.AddHours(3);
        Assert.Equal(TicketTypeOutcome.Ok, await _f.Service<CatalogService>().CreateTicketTypeAsync(o.Id, ev.Id,
            new() { Name = "GA", Price = 5, Capacity = 5, SalesEndLocal = salesEnd }));

        var shorter = HttpExtensions.EventFields(name, Stamp(ev.StartsAtUtc), Stamp(ev.StartsAtUtc.AddHours(2)));
        var r = await o.Client.PostFormAsync($"/organiser/events/{ev.Id}/edit", shorter, $"/organiser/events/{ev.Id}/edit");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("ticket sales", await Body(r), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ev.EndsAtUtc, await _f.WithDbAsync(db => db.Events.Where(e => e.Id == ev.Id).Select(e => e.EndsAtUtc).SingleAsync()));

        // The service refuses too (bool wrapper), and extending or equalling the sales end is fine.
        var f2 = new Core.Models.EventForm { Name = name, Venue = "Hall", Description = "d", TimeZoneId = "UTC", StartLocal = ev.StartsAtUtc, EndLocal = ev.StartsAtUtc.AddHours(2) };
        Assert.False(await _f.Service<CatalogService>().UpdateEventAsync(o.Id, ev.Id, f2));
        var ok = HttpExtensions.EventFields(name, Stamp(ev.StartsAtUtc), Stamp(salesEnd));
        Assert.Equal(HttpStatusCode.Redirect, (await o.Client.PostFormAsync($"/organiser/events/{ev.Id}/edit", ok, $"/organiser/events/{ev.Id}/edit")).StatusCode);
    }

    // ---------- #11 check-in window ----------

    [Fact]
    public async Task F11_checkin_before_the_window_is_NOT_STARTED_and_opens_six_hours_before_start()
    {
        var fx = new DbFixture();
        await fx.InitializeAsync();
        try
        {
            var (eventId, typeId) = await fx.SeedAsync(5);
            var id = (await fx.Service.ReserveAndIssueAsync(typeId, 1)).PublicIds[0];
            fx.Time.Set(DbFixture.T0.AddDays(-30));
            Assert.Equal(CheckInResult.NotStarted, await fx.Service.CheckInInWindowAsync(id, eventId));
            fx.Time.Set(DbFixture.T0 - TimeSpan.FromHours(6) - TimeSpan.FromSeconds(1));
            Assert.Equal(CheckInResult.NotStarted, await fx.Service.CheckInInWindowAsync(id, eventId));
            fx.Time.Set(DbFixture.T0 - TimeSpan.FromHours(6));
            Assert.Equal(CheckInResult.Ok, await fx.Service.CheckInInWindowAsync(id, eventId));
        }
        finally { await fx.DisposeAsync(); }
    }

    // ---------- #12 slug suffix ----------

    [Fact]
    public async Task F12_every_slug_gets_a_random_suffix()
    {
        var a = await OrganiserAsync("f12a");
        var b = await OrganiserAsync("f12b");
        var name = "Slug Probe " + Guid.NewGuid().ToString("N")[..8];
        var e1 = await _f.Service<CatalogService>().CreateEventAsync(a.Id, new() { Name = name, TimeZoneId = "UTC", StartLocal = DateTime.UtcNow.AddDays(5), EndLocal = DateTime.UtcNow.AddDays(5).AddHours(1) });
        var e2 = await _f.Service<CatalogService>().CreateEventAsync(b.Id, new() { Name = name, TimeZoneId = "UTC", StartLocal = DateTime.UtcNow.AddDays(5), EndLocal = DateTime.UtcNow.AddDays(5).AddHours(1) });
        var re = new Regex("^slug-probe-[0-9a-f]{8}-[0-9a-f]{6}$");
        Assert.Matches(re, e1.Slug!);
        Assert.Matches(re, e2.Slug!);
        Assert.NotEqual(e1.Slug, e2.Slug);
        Assert.True(DomainRules.IsValidSlug(e1.Slug));
    }

    // ---------- #13 disable door staff ----------

    [Fact]
    public async Task F13_organiser_can_disable_door_staff_and_the_scanner_token_stops_working()
    {
        var o = await OrganiserAsync("f13");
        var other = await OrganiserAsync("f13x");
        var doorEmail = U("f13-door");
        var doorId = await _f.CreateUserAsync(doorEmail, Roles.DoorStaff, o.Id);
        var (eventId, _) = await EventWithTypeAsync(o.Id, "F13 " + Guid.NewGuid().ToString("N")[..6], true, TimeSpan.FromMinutes(30));

        var door = await _f.LoginAsync(doorEmail);
        var token = await TokenViaCookieAsync(door);
        var before = await ScanAsync(_f.NewClient(), token, "AAAAAAAAAAAAAAAAAAAAAA", eventId);
        Assert.Equal(HttpStatusCode.Conflict, before.Status); // authenticated: INVALID ticket id, not 401

        // Another organiser cannot disable this account (404, nothing changes).
        var denied = await other.Client.PostFormAsync($"/organiser/doorstaff/{doorId}/disable", new(), "/organiser/doorstaff");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ScanAsync(_f.NewClient(), token, "AAAAAAAAAAAAAAAAAAAAAA", eventId)).Status);

        var ok = await o.Client.PostFormAsync($"/organiser/doorstaff/{doorId}/disable", new(), "/organiser/doorstaff");
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);

        var after = await ScanAsync(_f.NewClient(), token, "AAAAAAAAAAAAAAAAAAAAAA", eventId);
        Assert.Equal(HttpStatusCode.Unauthorized, after.Status);

        var relogin = await Body(await _f.NewClient().PostFormAsync("/account/login", new() { ["Email"] = doorEmail, ["Password"] = EventPassFactory.StrongPassword }));
        Assert.Contains("Invalid e-mail or password.", relogin);
        Assert.Contains("Disabled", await Body(await o.Client.GetAsync("/organiser/doorstaff")));

        // Re-enable restores access.
        Assert.Equal(HttpStatusCode.Redirect, (await o.Client.PostFormAsync($"/organiser/doorstaff/{doorId}/enable", new(), "/organiser/doorstaff")).StatusCode);
        var again = await _f.LoginAsync(doorEmail);
        var token2 = await TokenViaCookieAsync(again);
        Assert.Equal(HttpStatusCode.Conflict, (await ScanAsync(_f.NewClient(), token2, "AAAAAAAAAAAAAAAAAAAAAA", eventId)).Status);
    }

    [Fact]
    public async Task F13_a_token_is_rejected_when_the_role_was_removed_after_it_was_issued()
    {
        var o = await OrganiserAsync("f13r");
        var doorEmail = U("f13-role");
        var doorId = await _f.CreateUserAsync(doorEmail, Roles.DoorStaff, o.Id);
        var (eventId, _) = await EventWithTypeAsync(o.Id, "F13r " + Guid.NewGuid().ToString("N")[..6], true, TimeSpan.FromMinutes(30));
        var token = await TokenViaCookieAsync(await _f.LoginAsync(doorEmail));
        using (var scope = _f.Services.CreateScope())
        {
            var um = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var u = (await um.FindByIdAsync(doorId))!;
            Assert.True((await um.RemoveFromRoleAsync(u, Roles.DoorStaff)).Succeeded);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await ScanAsync(_f.NewClient(), token, "AAAAAAAAAAAAAAAAAAAAAA", eventId)).Status);
    }

    // ---------- #14 rate limit login ----------

    [Fact]
    public async Task F14_login_is_rate_limited_per_ip()
    {
        using var f = new EventPassFactory { LoginLimit = 3 };
        var c = f.NewClient();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
            codes.Add((await c.PostFormAsync("/account/login", new() { ["Email"] = U("f14"), ["Password"] = "Wrong!Passw0rd#9" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, codes[3]);
        Assert.All(codes.Take(3), s => Assert.Equal(HttpStatusCode.OK, s));
    }

    // ---------- #15 headers ----------

    [Theory]
    [InlineData("/")]
    [InlineData("/does-not-exist")]
    [InlineData("/account/login")]
    [InlineData("/scan")]
    public async Task F15_permissions_policy_and_cross_origin_opener_policy_are_sent(string path)
    {
        var r = await _f.NewClient().GetAsync(path);
        var pp = r.Headers.GetValues("Permissions-Policy").Single();
        Assert.Contains("camera=(self)", pp);   // the door scanner page needs the camera
        Assert.Contains("microphone=()", pp);
        Assert.Contains("geolocation=()", pp);
        Assert.DoesNotContain("interest-cohort", pp);   // retired feature: Chromium logs "Unrecognized feature"
        Assert.Equal("same-origin", r.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
    }

    // ---------- #16 SQL logging and AllowedHosts ----------

    [Fact]
    public async Task F16_production_does_not_log_sql_and_only_allows_localhost_hosts_by_default()
    {
        using var f = new EventPassFactory { Environment = "Production", HttpsPort = "443", AllowedHosts = null };
        Assert.Equal("localhost;127.0.0.1", f.Services.GetRequiredService<IConfiguration>()["AllowedHosts"]);
        var c = f.NewClient(new Uri("https://localhost"));
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/")).StatusCode);
        var evil = new HttpRequestMessage(HttpMethod.Get, "/");
        evil.Headers.Host = "evil.test";
        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(evil)).StatusCode);
        Assert.DoesNotContain(f.Logs.Snapshot(), m => m.Contains("Executed DbCommand"));
        Assert.Equal("Warning", f.Services.GetRequiredService<IConfiguration>()["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"]);
    }

    [Fact]
    public async Task F16_allowed_hosts_can_be_set_from_configuration_and_development_stays_open()
    {
        using var custom = new EventPassFactory { Environment = "Production", HttpsPort = "443", AllowedHosts = "tickets.example.test" };
        var c = custom.NewClient(new Uri("https://tickets.example.test"));
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await custom.NewClient(new Uri("https://localhost")).GetAsync("/")).StatusCode);

        using var dev = new EventPassFactory { AllowedHosts = null };
        var req = new HttpRequestMessage(HttpMethod.Get, "/");
        req.Headers.Host = "anything.test";
        Assert.Equal(HttpStatusCode.OK, (await dev.NewClient().SendAsync(req)).StatusCode);
    }

    // ---------- #17 /api/events ----------

    [Fact]
    public async Task F17_api_events_exposes_remaining_only()
    {
        var o = await OrganiserAsync("f17");
        var name = "F17 " + Guid.NewGuid().ToString("N")[..6];
        var (eventId, typeId) = await EventWithTypeAsync(o.Id, name, true, TimeSpan.FromDays(4), capacity: 8);
        Assert.Equal(ReserveStatus.Ok, (await _f.Service<TicketingService>().ReserveAndIssueAsync(typeId, 3)).Status);
        var json = JsonDocument.Parse(await _f.NewClient().GetStringAsync("/api/events")).RootElement;
        var ev = json.EnumerateArray().Single(e => e.GetProperty("name").GetString() == name);
        var t = ev.GetProperty("ticketTypes").EnumerateArray().Single();
        Assert.Equal(5, t.GetProperty("remaining").GetInt32());
        var names = t.EnumerateObject().Select(p => p.Name.ToLowerInvariant()).ToList();
        Assert.DoesNotContain("capacity", names);
        Assert.DoesNotContain("sold", names);
    }

    // ---------- #18 past events ----------

    [Fact]
    public async Task F18_organiser_cannot_create_an_event_in_the_past_or_move_one_into_the_past()
    {
        var o = await OrganiserAsync("f18");
        var name = "F18 past " + Guid.NewGuid().ToString("N")[..6];
        var past = DateTime.UtcNow.AddDays(-10);
        var r = await o.Client.PostFormAsync("/organiser/events/create", HttpExtensions.EventFields(name, Stamp(past), Stamp(past.AddHours(2))));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("past", await Body(r), StringComparison.OrdinalIgnoreCase);
        Assert.False(await _f.WithDbAsync(db => db.Events.AnyAsync(e => e.Name == name)));

        var future = DateTime.UtcNow.AddDays(10);
        var okName = "F18 future " + Guid.NewGuid().ToString("N")[..6];
        Assert.Equal(HttpStatusCode.Redirect, (await o.Client.PostFormAsync("/organiser/events/create", HttpExtensions.EventFields(okName, Stamp(future), Stamp(future.AddHours(2))))).StatusCode);

        var ev = await _f.WithDbAsync(db => db.Events.SingleAsync(e => e.Name == okName));
        var move = await o.Client.PostFormAsync($"/organiser/events/{ev.Id}/edit", HttpExtensions.EventFields(okName, Stamp(past), Stamp(past.AddHours(2))), $"/organiser/events/{ev.Id}/edit");
        Assert.Equal(HttpStatusCode.OK, move.StatusCode);
        Assert.Equal(ev.StartsAtUtc, await _f.WithDbAsync(db => db.Events.Where(e => e.Id == ev.Id).Select(e => e.StartsAtUtc).SingleAsync()));
    }

    [Fact]
    public async Task F18_ticket_types_cannot_be_added_to_an_ended_event_but_an_ended_event_can_still_be_edited()
    {
        var o = await OrganiserAsync("f18b");
        var name = "F18 ended " + Guid.NewGuid().ToString("N")[..6];
        var ended = await _f.CreateEventAsync(o.Id, name, true, TimeSpan.FromDays(-3), TimeSpan.FromHours(2));
        var r = await o.Client.PostFormAsync($"/organiser/events/{ended.Id}/tickets", new() { ["Name"] = "Late", ["Price"] = "5", ["Capacity"] = "5" }, $"/organiser/events/{ended.Id}/tickets");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("ended", await Body(r), StringComparison.OrdinalIgnoreCase);
        Assert.False(await _f.WithDbAsync(db => db.TicketTypes.AnyAsync(t => t.EventId == ended.Id)));

        // Editing text of an ended event (times unchanged) is still allowed.
        var fields = HttpExtensions.EventFields(name, Stamp(ended.StartsAtUtc), Stamp(ended.EndsAtUtc));
        fields["Venue"] = "New hall";
        Assert.Equal(HttpStatusCode.Redirect, (await o.Client.PostFormAsync($"/organiser/events/{ended.Id}/edit", fields, $"/organiser/events/{ended.Id}/edit")).StatusCode);
        Assert.Equal("New hall", await _f.WithDbAsync(db => db.Events.Where(e => e.Id == ended.Id).Select(e => e.Venue).SingleAsync()));
    }

    // ---------- #19 ambiguous DST times ----------

    [Fact]
    public void F19_an_ambiguous_wall_time_resolves_to_the_earlier_daylight_instance()
    {
        // Europe/London 2026-10-25 01:30 happens twice: 00:30Z (BST) and 01:30Z (GMT). The earlier one is chosen.
        Assert.Equal(new DateTime(2026, 10, 25, 0, 30, 0, DateTimeKind.Utc), TimeZones.LocalToUtc(new DateTime(2026, 10, 25, 1, 30, 0), "Europe/London"));
        // America/New_York 2026-11-01 01:30 happens twice: 05:30Z (EDT) and 06:30Z (EST).
        Assert.Equal(new DateTime(2026, 11, 1, 5, 30, 0, DateTimeKind.Utc), TimeZones.LocalToUtc(new DateTime(2026, 11, 1, 1, 30, 0), "America/New_York"));
        // Unambiguous times and gap times are unchanged.
        Assert.Equal(new DateTime(2026, 10, 25, 3, 0, 0, DateTimeKind.Utc), TimeZones.LocalToUtc(new DateTime(2026, 10, 25, 3, 0, 0), "Europe/London"));
        Assert.Null(TimeZones.LocalToUtc(new DateTime(2026, 3, 29, 1, 30, 0), "Europe/London"));
    }
}
