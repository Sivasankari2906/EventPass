using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EventPass.Core.Entities;
using EventPass.Core.Services;
using EventPass.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace EventPass.Tests;

/// <summary>Stage 2B: checkout, tickets, QR ownership, refunds, door scanner + JWT, reports, CSV, rate limits.</summary>
public class Stage2BTests : IClassFixture<EventPassFactory>
{
    private readonly EventPassFactory _f;
    public Stage2BTests(EventPassFactory f) => _f = f;

    private static string U(string tag) => $"{tag}-{Guid.NewGuid():N}@example.test";

    // ---------- helpers ----------

    private sealed record Org(string Id, string Email, Event Event, int TypeId);

    private async Task<Org> NewOrgAsync(string tag, int capacity = 10, TimeSpan? startsIn = null, TimeSpan? length = null, decimal price = 10m, bool publish = true)
    {
        var email = U(tag);
        var id = await _f.CreateUserAsync(email, Roles.Organiser, firstName: "Olga");
        var ev = await _f.CreateEventAsync(id, "Event " + tag, publish, startsIn ?? TimeSpan.FromMinutes(30), length);
        var cat = _f.Service<CatalogService>();
        await cat.CreateTicketTypeAsync(id, ev.Id, new() { Name = "GA", Price = price, Capacity = capacity });
        var typeId = await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.EventId == ev.Id).Select(t => t.Id).FirstAsync());
        return new Org(id, email, ev, typeId);
    }

    private async Task<(HttpClient Client, string Id, string Email)> NewAttendeeAsync(string tag = "att", string? first = "Alex")
    {
        var email = U(tag);
        var id = await _f.CreateUserAsync(email, Roles.Attendee, firstName: first);
        return (await _f.LoginAsync(email), id, email);
    }

    private static Dictionary<string, string> Buy(int typeId, int qty, Guid? key = null) => new()
    {
        ["key"] = (key ?? Guid.NewGuid()).ToString(), [$"qty[{typeId}]"] = qty.ToString()
    };

    private Task<HttpResponseMessage> CheckoutAsync(HttpClient c, Event ev, Dictionary<string, string> fields) =>
        c.PostFormAsync($"/e/{ev.Slug}/checkout", fields, $"/e/{ev.Slug}");

    private Task<List<string>> TicketIdsAsync(int eventId) =>
        _f.WithDbAsync(db => db.Tickets.Where(t => t.EventId == eventId).OrderBy(t => t.Id).Select(t => t.PublicId).ToListAsync());

    private async Task<string> BuyOneAsync(HttpClient c, Org o)
    {
        var before = await TicketIdsAsync(o.Event.Id);
        var r = await CheckoutAsync(c, o.Event, Buy(o.TypeId, 1));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        return (await TicketIdsAsync(o.Event.Id)).Except(before).Single();
    }

    private static string Mint(string sub, string role, string org, string? key = null, string aud = JwtSettings.Audience,
        string iss = JwtSettings.Issuer, DateTime? expires = null, SecurityKey? signingKey = null)
    {
        var exp = expires ?? DateTime.UtcNow.AddMinutes(10);
        var k = signingKey ?? new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key ?? EventPassFactory.TestJwtKey));
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = iss, Audience = aud, NotBefore = exp.AddMinutes(-10), IssuedAt = exp.AddMinutes(-10), Expires = exp,
            Claims = new Dictionary<string, object> { ["sub"] = sub, ["role"] = role, ["org"] = org },
            SigningCredentials = new SigningCredentials(k, SecurityAlgorithms.HmacSha256)
        });
    }

    private static async Task<(HttpStatusCode Status, JsonElement Json, string Body)> ScanRawAsync(HttpClient c, string? token, string? publicId, int eventId)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/checkin")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { publicId, eventId }), Encoding.UTF8, "application/json")
        };
        if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var r = await c.SendAsync(req);
        var body = await r.Content.ReadAsStringAsync();
        JsonElement json = default;
        if (body.StartsWith('{')) json = JsonDocument.Parse(body).RootElement.Clone();
        return (r.StatusCode, json, body);
    }

    private static async Task<string> ScanResultAsync(HttpClient c, string token, string id, int eventId)
    {
        var (_, j, body) = await ScanRawAsync(c, token, id, eventId);
        Assert.True(j.ValueKind == JsonValueKind.Object, "no JSON: " + body);
        return j.GetProperty("result").GetString()!;
    }

    /// <summary>Real flow: logged-in (cookie) client asks /scan/token for the JWT, like the scan page does.</summary>
    private static async Task<string> TokenViaCookieAsync(HttpClient loggedIn)
    {
        var csrf = await loggedIn.TokenFromAsync("/scan");
        var req = new HttpRequestMessage(HttpMethod.Post, "/scan/token");
        req.Headers.Add("RequestVerificationToken", csrf);
        var r = await loggedIn.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;
    }

    private static async Task<string> BodyAsync(HttpResponseMessage r) => await r.Content.ReadAsStringAsync();

    // ---------- the full flow over HTTP ----------

    [Fact]
    public async Task Full_flow_over_http_register_to_second_scan_already_used()
    {
        var orgEmail = U("flow-org");
        var org = _f.NewClient();
        var reg = await org.PostFormAsync("/account/register", new()
        {
            ["Email"] = orgEmail, ["Password"] = EventPassFactory.StrongPassword, ["ConfirmPassword"] = EventPassFactory.StrongPassword,
            ["AccountType"] = "Organiser", ["FirstName"] = "Olga"
        });
        Assert.Equal(HttpStatusCode.Redirect, reg.StatusCode);

        var name = "Flow " + Guid.NewGuid().ToString("N")[..8];
        var start = DateTime.UtcNow.AddMinutes(45);
        var create = await org.PostFormAsync("/organiser/events/create",
            HttpExtensions.EventFields(name, start.ToString("yyyy-MM-ddTHH:mm"), start.AddHours(3).ToString("yyyy-MM-ddTHH:mm")));
        Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);
        var ev = await _f.WithDbAsync(db => db.Events.SingleAsync(e => e.Name == name));
        var tt = await org.PostFormAsync($"/organiser/events/{ev.Id}/tickets", new() { ["Name"] = "GA", ["Price"] = "12.50", ["Capacity"] = "10" }, $"/organiser/events/{ev.Id}/tickets");
        Assert.Equal(HttpStatusCode.Redirect, tt.StatusCode);
        var pub = await org.PostFormAsync($"/organiser/events/{ev.Id}/publish", new(), "/organiser/events");
        Assert.Equal(HttpStatusCode.Redirect, pub.StatusCode);
        var typeId = await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.EventId == ev.Id).Select(t => t.Id).SingleAsync());

        var attEmail = U("flow-att");
        var att = _f.NewClient();
        var areg = await att.PostFormAsync("/account/register", new()
        {
            ["Email"] = attEmail, ["Password"] = EventPassFactory.StrongPassword, ["ConfirmPassword"] = EventPassFactory.StrongPassword,
            ["AccountType"] = "Attendee", ["FirstName"] = "Ann"
        });
        Assert.Equal(HttpStatusCode.Redirect, areg.StatusCode);

        // Live total (public JSON).
        var quote = await att.GetStringAsync($"/e/{ev.Slug}/quote?qty[{typeId}]=2");
        Assert.Equal("25.00", JsonDocument.Parse(quote).RootElement.GetProperty("total").GetString());

        var buy = await CheckoutAsync(att, ev, Buy(typeId, 2));
        Assert.Equal(HttpStatusCode.Redirect, buy.StatusCode);
        var confirm = await att.GetAsync(buy.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Contains("simulated payment", await BodyAsync(confirm));

        var mine = await att.GetStringAsync("/my/tickets");
        var ids = await TicketIdsAsync(ev.Id);
        Assert.Equal(2, ids.Count);
        Assert.All(ids, id => Assert.Contains($"/tickets/{id}/qr.png", mine));
        Assert.Contains("Valid", mine);

        var qr = await att.GetAsync($"/tickets/{ids[0]}/qr.png");
        Assert.Equal(HttpStatusCode.OK, qr.StatusCode);
        Assert.Equal("image/png", qr.Content.Headers.ContentType!.MediaType);
        var png = await qr.Content.ReadAsByteArrayAsync();
        Assert.True(png.Length > 100 && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47);

        // Door staff created by the organiser through the UI, then scans using the JWT.
        var doorEmail = U("flow-door");
        var door = await org.PostFormAsync("/organiser/doorstaff/create", new() { ["Email"] = doorEmail, ["InitialPassword"] = EventPassFactory.StrongPassword });
        Assert.Equal(HttpStatusCode.Redirect, door.StatusCode);
        var doorClient = await _f.LoginAsync(doorEmail);
        var scanPage = await doorClient.GetStringAsync("/scan");
        Assert.Contains(name, scanPage);
        var token = await TokenViaCookieAsync(doorClient);

        var api = _f.NewClient();
        var (st1, j1, b1) = await ScanRawAsync(api, token, ids[0], ev.Id);
        Assert.Equal(HttpStatusCode.OK, st1);
        Assert.Equal("OK", j1.GetProperty("result").GetString());
        Assert.Equal("GA", j1.GetProperty("ticketType").GetString());
        Assert.Equal("Ann", j1.GetProperty("firstName").GetString());
        Assert.Equal(1, j1.GetProperty("checkedIn").GetInt32());
        Assert.Equal(2, j1.GetProperty("total").GetInt32());
        Assert.DoesNotContain("@", b1); // first name only, no e-mail
        Assert.Equal("ALREADY_USED", await ScanResultAsync(api, token, ids[0], ev.Id));
        Assert.Contains("Checked in", await att.GetStringAsync("/my/tickets"));
    }

    // ---------- concurrency ----------

    [Fact]
    public async Task Twenty_parallel_http_scans_of_one_ticket_give_exactly_one_OK()
    {
        var o = await NewOrgAsync("par-scan");
        var (att, _, _) = await NewAttendeeAsync();
        var id = await BuyOneAsync(att, o);
        var token = Mint(o.Id, Roles.Organiser, o.Id);
        var api = _f.NewClient();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => ScanResultAsync(api, token, id, o.Event.Id)));
        Assert.Equal(1, results.Count(r => r == "OK"));
        Assert.Equal(19, results.Count(r => r == "ALREADY_USED"));
    }

    [Fact]
    public async Task Twenty_parallel_http_checkouts_for_five_tickets_issue_exactly_five()
    {
        var o = await NewOrgAsync("par-buy", capacity: 5);
        var email = U("par-buyer");
        await _f.CreateUserAsync(email, Roles.Attendee);
        var clients = new List<HttpClient>();
        for (var i = 0; i < 20; i++) clients.Add(await _f.LoginAsync(email));
        var responses = await Task.WhenAll(clients.Select(c => CheckoutAsync(c, o.Event, Buy(o.TypeId, 1))));
        Assert.Equal(5, responses.Count(r => r.StatusCode == HttpStatusCode.Redirect));
        // The other 15 are refused: 409 (lost the atomic UPDATE) or 400 (page already showed sold out).
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Redirect),
            r => Assert.True(r.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest, r.StatusCode.ToString()));
        Assert.Equal(5, (await TicketIdsAsync(o.Event.Id)).Count);
        Assert.Equal(5, await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.Id == o.TypeId).Select(t => t.Sold).SingleAsync()));
    }

    // ---------- QR ownership ----------

    [Fact]
    public async Task Qr_route_requires_login_and_ownership()
    {
        var o = await NewOrgAsync("qr");
        var other = await NewOrgAsync("qr-other");
        var (a, _, _) = await NewAttendeeAsync("qr-a");
        var (b, _, _) = await NewAttendeeAsync("qr-b");
        var id = await BuyOneAsync(a, o);
        var url = $"/tickets/{id}/qr.png";

        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync(url)).StatusCode);
        var anon = await _f.NewClient().GetAsync(url);
        Assert.Equal(HttpStatusCode.Redirect, anon.StatusCode);
        Assert.Contains("/account/login", anon.Headers.Location!.ToString());

        Assert.Equal(HttpStatusCode.OK, (await (await _f.LoginAsync(o.Email)).GetAsync(url)).StatusCode);          // organiser of that event
        Assert.Equal(HttpStatusCode.NotFound, (await (await _f.LoginAsync(other.Email)).GetAsync(url)).StatusCode); // another organiser
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync("/tickets/AAAAAAAAAAAAAAAAAAAAAA/qr.png")).StatusCode); // unknown but well-formed
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync("/tickets/not-an-id/qr.png")).StatusCode);
    }

    // ---------- /api/checkin authorisation ----------

    [Fact]
    public async Task Anonymous_and_cookie_only_calls_to_checkin_get_401()
    {
        var o = await NewOrgAsync("anon");
        var api = _f.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await ScanRawAsync(api, null, "AAAAAAAAAAAAAAAAAAAAAA", o.Event.Id)).Status);
        // A logged-in organiser's cookie is NOT accepted on this endpoint (Bearer only, so it cannot be CSRF'd).
        var orgClient = await _f.LoginAsync(o.Email);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ScanRawAsync(orgClient, null, "AAAAAAAAAAAAAAAAAAAAAA", o.Event.Id)).Status);
    }

    [Fact]
    public async Task Attendee_calling_checkin_gets_403_and_cannot_get_a_scan_token()
    {
        var o = await NewOrgAsync("att403");
        var (a, aid, _) = await NewAttendeeAsync();
        var id = await BuyOneAsync(a, o);
        var (st, _, _) = await ScanRawAsync(_f.NewClient(), Mint(aid, Roles.Attendee, o.Id), id, o.Event.Id);
        Assert.Equal(HttpStatusCode.Forbidden, st);
        Assert.Equal(TicketStatus.Valid, await _f.WithDbAsync(db => db.Tickets.Where(t => t.PublicId == id).Select(t => t.Status).SingleAsync()));

        var csrfPage = await a.GetAsync("/scan");                        // attendee is not allowed on the page ...
        Assert.Equal(HttpStatusCode.Redirect, csrfPage.StatusCode);
        Assert.Contains("accessdenied", csrfPage.Headers.Location!.ToString().ToLowerInvariant());
        var tok = await a.PostFormAsync("/scan/token", new(), "/");      // ... nor to the token endpoint
        Assert.Equal(HttpStatusCode.Redirect, tok.StatusCode);
    }

    [Fact]
    public async Task Door_staff_of_organiser_A_cannot_scan_organiser_B_event()
    {
        var a = await NewOrgAsync("scope-a");
        var b = await NewOrgAsync("scope-b");
        var doorEmail = U("door-a");
        var doorId = await _f.CreateUserAsync(doorEmail, Roles.DoorStaff, organiserId: a.Id);
        var (att, _, _) = await NewAttendeeAsync();
        var idB = await BuyOneAsync(att, b);
        var idA = await BuyOneAsync(att, a);

        var door = await _f.LoginAsync(doorEmail);
        var token = await TokenViaCookieAsync(door);
        var api = _f.NewClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await ScanRawAsync(api, token, idB, b.Event.Id)).Status);
        Assert.Equal(TicketStatus.Valid, await _f.WithDbAsync(db => db.Tickets.Where(t => t.PublicId == idB).Select(t => t.Status).SingleAsync()));
        Assert.Equal("OK", await ScanResultAsync(api, token, idA, a.Event.Id));
        // Organiser A (valid token) is also refused on B's event.
        Assert.Equal(HttpStatusCode.Forbidden, (await ScanRawAsync(api, Mint(a.Id, Roles.Organiser, a.Id), idB, b.Event.Id)).Status);
        // The /scan page lists only the linked organiser's events.
        var page = await door.GetStringAsync("/scan");
        Assert.Contains(a.Event.Name, page);
        Assert.DoesNotContain(b.Event.Name, page);
        _ = doorId;
    }

    [Fact]
    public async Task Scan_results_cover_wrong_event_invalid_not_started_and_ended()
    {
        var o = await NewOrgAsync("results");
        var second = await _f.CreateEventAsync(o.Id, "Second " + Guid.NewGuid().ToString("N")[..6], true, TimeSpan.FromMinutes(20));
        var (att, _, _) = await NewAttendeeAsync();
        var id = await BuyOneAsync(att, o);
        var token = Mint(o.Id, Roles.Organiser, o.Id);
        var api = _f.NewClient();
        Assert.Equal("WRONG_EVENT", await ScanResultAsync(api, token, id, second.Id));
        Assert.Equal("INVALID", await ScanResultAsync(api, token, "AAAAAAAAAAAAAAAAAAAAAA", o.Event.Id));
        Assert.Equal("INVALID", await ScanResultAsync(api, token, "garbage'; DROP TABLE Tickets;--", o.Event.Id));

        var far = await _f.CreateEventAsync(o.Id, "Far " + Guid.NewGuid().ToString("N")[..6], true, TimeSpan.FromHours(7));
        Assert.Equal("NOT_STARTED", await ScanResultAsync(api, token, id, far.Id));
        var edge = await _f.CreateEventAsync(o.Id, "Edge " + Guid.NewGuid().ToString("N")[..6], true, TimeSpan.FromHours(5.5));
        Assert.Equal("WRONG_EVENT", await ScanResultAsync(api, token, id, edge.Id)); // window already open at 5.5 h (past the NOT_STARTED check)

        var past = await _f.CreateEventAsync(o.Id, "Past " + Guid.NewGuid().ToString("N")[..6], true, TimeSpan.FromHours(-5), TimeSpan.FromHours(2));
        Assert.Equal("EVENT_ENDED", await ScanResultAsync(api, token, id, past.Id));
    }

    // ---------- refunds ----------

    [Fact]
    public async Task Refund_frees_capacity_and_a_refunded_ticket_scans_as_REFUNDED()
    {
        var o = await NewOrgAsync("refund", capacity: 2);
        var (a, _, _) = await NewAttendeeAsync("ref-a");
        var (b, _, _) = await NewAttendeeAsync("ref-b");
        var id = await BuyOneAsync(a, o);
        Assert.Equal(1, await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.Id == o.TypeId).Select(t => t.Sold).SingleAsync()));

        // Another attendee cannot refund it (404, nothing changes).
        var bad = await b.PostFormAsync($"/tickets/{id}/refund", new(), "/my/tickets");
        Assert.Equal(HttpStatusCode.NotFound, bad.StatusCode);
        Assert.Equal(TicketStatus.Valid, await _f.WithDbAsync(db => db.Tickets.Where(t => t.PublicId == id).Select(t => t.Status).SingleAsync()));

        var ok = await a.PostFormAsync($"/tickets/{id}/refund", new(), "/my/tickets");
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        Assert.Equal(0, await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.Id == o.TypeId).Select(t => t.Sold).SingleAsync()));
        Assert.Contains("Refunded", await a.GetStringAsync("/my/tickets"));
        // Capacity is available again for someone else.
        await BuyOneAsync(b, o); await BuyOneAsync(b, o);

        Assert.Equal("REFUNDED", await ScanResultAsync(_f.NewClient(), Mint(o.Id, Roles.Organiser, o.Id), id, o.Event.Id));
        // Second refund is harmless and does not free capacity twice.
        await a.PostFormAsync($"/tickets/{id}/refund", new(), "/my/tickets");
        Assert.Equal(2, await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.Id == o.TypeId).Select(t => t.Sold).SingleAsync()));
    }

    [Fact]
    public async Task Refund_after_event_start_is_rejected_for_attendee_but_allowed_for_organiser()
    {
        var o = await NewOrgAsync("late", startsIn: TimeSpan.FromHours(-1), length: TimeSpan.FromHours(3));
        var (a, _, _) = await NewAttendeeAsync();
        var id = await BuyOneAsync(a, o);
        var r = await a.PostFormAsync($"/tickets/{id}/refund", new(), "/my/tickets");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Contains("Refunds are closed", await a.GetStringAsync("/my/tickets"));
        Assert.Equal(TicketStatus.Valid, await _f.WithDbAsync(db => db.Tickets.Where(t => t.PublicId == id).Select(t => t.Status).SingleAsync()));
        Assert.DoesNotContain("Refund</button>", await a.GetStringAsync("/my/tickets")); // no refund button once started

        var org = await _f.LoginAsync(o.Email);
        var orgR = await org.PostFormAsync($"/tickets/{id}/refund", new(), $"/organiser/events/{o.Event.Id}/report");
        Assert.Equal(HttpStatusCode.Redirect, orgR.StatusCode);
        Assert.Equal(TicketStatus.Refunded, await _f.WithDbAsync(db => db.Tickets.Where(t => t.PublicId == id).Select(t => t.Status).SingleAsync()));
    }

    [Fact]
    public async Task Organiser_cannot_refund_a_ticket_of_another_organisers_event_and_checked_in_tickets_cannot_be_refunded()
    {
        var o = await NewOrgAsync("rf-o");
        var other = await NewOrgAsync("rf-x");
        var (a, _, _) = await NewAttendeeAsync();
        var id = await BuyOneAsync(a, o);
        var x = await _f.LoginAsync(other.Email);
        Assert.Equal(HttpStatusCode.NotFound, (await x.PostFormAsync($"/tickets/{id}/refund", new(), $"/organiser/events/{other.Event.Id}/report")).StatusCode);
        Assert.Equal("OK", await ScanResultAsync(_f.NewClient(), Mint(o.Id, Roles.Organiser, o.Id), id, o.Event.Id));
        await a.PostFormAsync($"/tickets/{id}/refund", new(), "/my/tickets");
        Assert.Equal(TicketStatus.CheckedIn, await _f.WithDbAsync(db => db.Tickets.Where(t => t.PublicId == id).Select(t => t.Status).SingleAsync()));
    }

    // ---------- JWT validation ----------

    [Fact]
    public async Task Bad_jwts_are_rejected_with_401_and_good_ones_work()
    {
        var o = await NewOrgAsync("jwt");
        var (a, _, _) = await NewAttendeeAsync();
        var id = await BuyOneAsync(a, o);
        var api = _f.NewClient();
        int Status(string t) => (int)ScanRawAsync(api, t, id, o.Event.Id).Result.Status;

        var good = Mint(o.Id, Roles.Organiser, o.Id);
        var parts = good.Split('.');
        var sig = parts[2].ToCharArray(); sig[5] = sig[5] == 'A' ? 'B' : 'A';
        var tamperedSig = $"{parts[0]}.{parts[1]}.{new string(sig)}";
        var payload = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(parts[1])).Replace("\"Organiser\"", "\"DoorStaff\"");
        var tamperedPayload = $"{parts[0]}.{Base64UrlEncoder.Encode(payload)}.{parts[2]}";
        var noneHeader = Base64UrlEncoder.Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}");
        var unsigned = $"{noneHeader}.{parts[1]}.";

        Assert.Equal(401, Status(Mint(o.Id, Roles.Organiser, o.Id, expires: DateTime.UtcNow.AddMinutes(-5))));        // expired
        Assert.Equal(401, Status(tamperedSig));
        Assert.Equal(401, Status(tamperedPayload));
        Assert.Equal(401, Status(unsigned));
        Assert.Equal(401, Status(Mint(o.Id, Roles.Organiser, o.Id, aud: "someone-else")));                          // wrong audience
        Assert.Equal(401, Status(Mint(o.Id, Roles.Organiser, o.Id, iss: "evil")));                                   // wrong issuer
        Assert.Equal(401, Status(Mint(o.Id, Roles.Organiser, o.Id, key: "another-signing-key-0123456789-abcdefghijklm"))); // wrong key
        Assert.Equal(401, Status("not.a.jwt"));
        Assert.Equal(TicketStatus.Valid, await _f.WithDbAsync(db => db.Tickets.Where(t => t.PublicId == id).Select(t => t.Status).SingleAsync()));
        // Clock skew is at most one minute: expired 30 s ago still passes, 5 min ago does not.
        Assert.Equal(200, Status(Mint(o.Id, Roles.Organiser, o.Id, expires: DateTime.UtcNow.AddSeconds(-30))));
    }

    [Fact]
    public async Task Scan_token_endpoint_needs_antiforgery_and_issues_a_ten_minute_token()
    {
        var o = await NewOrgAsync("tok");
        var c = await _f.LoginAsync(o.Email);
        var noToken = await c.PostAsync("/scan/token", null);
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        var jwt = await TokenViaCookieAsync(c);
        var parsed = new JsonWebTokenHandler().ReadJsonWebToken(jwt);
        Assert.Equal(JwtSettings.Issuer, parsed.Issuer);
        Assert.Contains(JwtSettings.Audience, parsed.Audiences);
        Assert.Equal(TimeSpan.FromMinutes(10), parsed.ValidTo - parsed.ValidFrom);
        Assert.Equal(o.Id, parsed.GetClaim("sub").Value);
    }

    [Fact]
    public async Task Jwt_key_rules_production_needs_a_key_of_at_least_32_bytes()
    {
        using (var f = new EventPassFactory { Environment = "Production", JwtKey = null, HttpsPort = "443" })
        {
            var ex = Assert.ThrowsAny<Exception>(() => f.CreateClient());
            Assert.Contains("EventPass__JwtKey", Flatten(ex));
        }
        using (var f = new EventPassFactory { Environment = "Production", JwtKey = "too-short", HttpsPort = "443" })
        {
            var ex = Assert.ThrowsAny<Exception>(() => f.CreateClient());
            var msg = Flatten(ex);
            Assert.Contains("at least 32 bytes", msg);
            Assert.DoesNotContain("too-short", msg); // the key is never echoed
        }
        using (var f = new EventPassFactory { Environment = "Production", JwtKey = EventPassFactory.TestJwtKey, HttpsPort = "443" })
        {
            var r = await f.NewClient(new Uri("https://localhost")).GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        using (var f = new EventPassFactory { JwtKey = null }) // Development: random key is generated
        {
            Assert.Equal(HttpStatusCode.OK, (await f.NewClient().GetAsync("/health")).StatusCode);
            Assert.DoesNotContain(f.Logs.Snapshot(), m => m.Contains(EventPassFactory.TestJwtKey));
        }
    }

    private static string Flatten(Exception e) => e.InnerException is null ? e.Message : e.Message + " | " + Flatten(e.InnerException);

    [Fact]
    public async Task Jwt_key_is_never_logged()
    {
        var o = await NewOrgAsync("nolog");
        await TokenViaCookieAsync(await _f.LoginAsync(o.Email));
        Assert.DoesNotContain(_f.Logs.Snapshot(), m => m.Contains(EventPassFactory.TestJwtKey));
    }

    // ---------- rate limiting ----------

    [Fact]
    public async Task Rate_limiter_returns_429_on_checkin_and_on_login()
    {
        using var f = new EventPassFactory { CheckInLimit = 5, LoginLimit = 3 };
        var api = f.NewClient();
        var token = Mint("u", Roles.Organiser, "u");
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 7; i++) codes.Add((await ScanRawAsync(api, token, "AAAAAAAAAAAAAAAAAAAAAA", 1)).Status);
        Assert.Equal(5, codes.Count(c => c != HttpStatusCode.TooManyRequests));
        Assert.Equal(2, codes.Count(c => c == HttpStatusCode.TooManyRequests));

        var login = f.NewClient();
        var l = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
            l.Add((await login.PostFormAsync("/account/login", new() { ["Email"] = "nobody@example.test", ["Password"] = "Wrong!Passw0rd#1" }, "/account/login")).StatusCode);
        Assert.Equal(3, l.Count(c => c != HttpStatusCode.TooManyRequests));
        Assert.Equal(2, l.Count(c => c == HttpStatusCode.TooManyRequests));
    }

    // ---------- checkout rules ----------

    [Fact]
    public async Task Checkout_is_idempotent_for_the_same_key()
    {
        var o = await NewOrgAsync("idem");
        var (a, aid, _) = await NewAttendeeAsync();
        var key = Guid.NewGuid();
        var r1 = await CheckoutAsync(a, o.Event, Buy(o.TypeId, 3, key));
        var r2 = await CheckoutAsync(a, o.Event, Buy(o.TypeId, 3, key));
        var r3 = await CheckoutAsync(a, o.Event, Buy(o.TypeId, 5, key)); // same key, different quantity: still the first order
        Assert.Equal(HttpStatusCode.Redirect, r1.StatusCode);
        Assert.Equal(r1.Headers.Location, r2.Headers.Location);
        Assert.Equal(r1.Headers.Location, r3.Headers.Location);
        Assert.Contains(key.ToString(), r1.Headers.Location!.ToString());
        Assert.Equal(3, (await TicketIdsAsync(o.Event.Id)).Count);
        Assert.Equal(1, await _f.WithDbAsync(db => db.Orders.CountAsync(x => x.UserId == aid)));
        Assert.Equal(3, await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.Id == o.TypeId).Select(t => t.Sold).SingleAsync()));
    }

    [Fact]
    public async Task Parallel_retries_of_the_same_key_create_one_order()
    {
        var o = await NewOrgAsync("idem-par");
        var email = U("idem-par-buyer");
        var uid = await _f.CreateUserAsync(email, Roles.Attendee);
        var key = Guid.NewGuid();
        var clients = new List<HttpClient>();
        for (var i = 0; i < 8; i++) clients.Add(await _f.LoginAsync(email));
        var rs = await Task.WhenAll(clients.Select(c => CheckoutAsync(c, o.Event, Buy(o.TypeId, 2, key))));
        Assert.All(rs, r => Assert.Equal(HttpStatusCode.Redirect, r.StatusCode));
        Assert.Equal(2, (await TicketIdsAsync(o.Event.Id)).Count);
        Assert.Equal(1, await _f.WithDbAsync(db => db.Orders.CountAsync(x => x.UserId == uid)));
    }

    [Theory]
    [InlineData("0", "Choose at least one")]
    [InlineData("-1", "must not be negative")]
    [InlineData("11", "at most 10")]
    [InlineData("abc", "whole numbers")]
    [InlineData("99999999999", "whole numbers")]
    public async Task Bad_quantities_are_rejected_and_nothing_is_issued(string qty, string message)
    {
        var o = await NewOrgAsync("qty", capacity: 50);
        var (a, _, _) = await NewAttendeeAsync();
        var r = await CheckoutAsync(a, o.Event, new() { ["key"] = Guid.NewGuid().ToString(), [$"qty[{o.TypeId}]"] = qty });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains(message, await BodyAsync(r));
        Assert.Empty(await TicketIdsAsync(o.Event.Id));
        Assert.Equal(0, await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.Id == o.TypeId).Select(t => t.Sold).SingleAsync()));
    }

    [Fact]
    public async Task Ten_is_allowed_eleven_across_two_types_is_not_and_missing_key_is_rejected()
    {
        var o = await NewOrgAsync("limit", capacity: 50);
        await _f.Service<CatalogService>().CreateTicketTypeAsync(o.Id, o.Event.Id, new() { Name = "VIP", Price = 50, Capacity = 50 });
        var vip = await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.EventId == o.Event.Id && t.Name == "VIP").Select(t => t.Id).SingleAsync());
        var (a, _, _) = await NewAttendeeAsync();

        var two = await CheckoutAsync(a, o.Event, new() { ["key"] = Guid.NewGuid().ToString(), [$"qty[{o.TypeId}]"] = "5", [$"qty[{vip}]"] = "6" });
        Assert.Equal(HttpStatusCode.BadRequest, two.StatusCode);
        Assert.Empty(await TicketIdsAsync(o.Event.Id));

        var nokey = await CheckoutAsync(a, o.Event, new() { [$"qty[{o.TypeId}]"] = "1" });
        Assert.Equal(HttpStatusCode.BadRequest, nokey.StatusCode);
        Assert.Empty(await TicketIdsAsync(o.Event.Id));

        var ok = await CheckoutAsync(a, o.Event, new() { ["key"] = Guid.NewGuid().ToString(), [$"qty[{o.TypeId}]"] = "4", [$"qty[{vip}]"] = "6" });
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        Assert.Equal(10, (await TicketIdsAsync(o.Event.Id)).Count);
        var conf = await BodyAsync(await a.GetAsync(ok.Headers.Location!.ToString()));
        Assert.Contains("340.00", conf);
    }

    [Fact]
    public async Task Sold_out_not_on_sale_and_unknown_types_give_clear_messages_and_issue_nothing()
    {
        var o = await NewOrgAsync("soldout", capacity: 1);
        var cat = _f.Service<CatalogService>();
        await cat.CreateTicketTypeAsync(o.Id, o.Event.Id, new() { Name = "Future", Price = 5, Capacity = 5, SalesStartLocal = DateTime.UtcNow.AddDays(2) });
        var future = await _f.WithDbAsync(db => db.TicketTypes.Where(t => t.Name == "Future" && t.EventId == o.Event.Id).Select(t => t.Id).SingleAsync());
        var (a, _, _) = await NewAttendeeAsync();
        await BuyOneAsync(a, o);
        var soldOut = await CheckoutAsync(a, o.Event, Buy(o.TypeId, 1));
        Assert.Equal(HttpStatusCode.BadRequest, soldOut.StatusCode);
        Assert.Contains("sold out", await BodyAsync(soldOut));
        var notYet = await CheckoutAsync(a, o.Event, Buy(future, 1));
        Assert.Equal(HttpStatusCode.BadRequest, notYet.StatusCode);
        Assert.Contains("sales have not started", await BodyAsync(notYet));
        var unknown = await CheckoutAsync(a, o.Event, Buy(999999, 1));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Single(await TicketIdsAsync(o.Event.Id));
        // Unpublished and ended events cannot be bought.
        var hidden = await NewOrgAsync("hidden", publish: false);
        Assert.Equal(HttpStatusCode.NotFound, (await a.PostFormAsync($"/e/{hidden.Event.Slug}/checkout", Buy(hidden.TypeId, 1), "/my/tickets")).StatusCode);
    }

    [Fact]
    public async Task Checkout_is_attendee_only_and_needs_antiforgery_and_login()
    {
        var o = await NewOrgAsync("authz");
        var (a, _, _) = await NewAttendeeAsync();
        // anonymous: redirected to login
        var anon = _f.NewClient();
        var token = await anon.TokenFromAsync("/account/login");
        var r = await anon.PostAsync($"/e/{o.Event.Slug}/checkout", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["key"] = Guid.NewGuid().ToString(), [$"qty[{o.TypeId}]"] = "1", ["__RequestVerificationToken"] = token }));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Contains("/account/login", r.Headers.Location!.ToString());
        // organiser: access denied
        var org = await _f.LoginAsync(o.Email);
        var orgR = await CheckoutAsync(org, o.Event, Buy(o.TypeId, 1));
        Assert.Equal(HttpStatusCode.Redirect, orgR.StatusCode);
        Assert.Contains("accessdenied", orgR.Headers.Location!.ToString().ToLowerInvariant());
        // no antiforgery token: 400
        var noCsrf = await a.PostAsync($"/e/{o.Event.Slug}/checkout", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["key"] = Guid.NewGuid().ToString(), [$"qty[{o.TypeId}]"] = "1" }));
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        Assert.Empty(await TicketIdsAsync(o.Event.Id));
        // refund POST without token: 400 as well
        var id = await BuyOneAsync(a, o);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsync($"/tickets/{id}/refund", new FormUrlEncodedContent(new Dictionary<string, string>()))).StatusCode);
    }

    [Fact]
    public async Task Quote_endpoint_gives_live_total_and_event_page_works_without_javascript()
    {
        var o = await NewOrgAsync("quote", capacity: 50, price: 12.5m);
        var c = _f.NewClient(); // anonymous: read-only and public
        var j = JsonDocument.Parse(await c.GetStringAsync($"/e/{o.Event.Slug}/quote?qty[{o.TypeId}]=3")).RootElement;
        Assert.Equal("37.50", j.GetProperty("total").GetString());
        Assert.Equal(3, j.GetProperty("count").GetInt32());
        var over = JsonDocument.Parse(await c.GetStringAsync($"/e/{o.Event.Slug}/quote?qty[{o.TypeId}]=11")).RootElement;
        Assert.Contains("at most 10", over.GetProperty("errors")[0].GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/e/no-such-event/quote?qty[1]=1")).StatusCode);

        var (a, _, _) = await NewAttendeeAsync();
        var html = await a.GetStringAsync($"/e/{o.Event.Slug}");
        Assert.Contains("Pay (demo)", html);
        Assert.Contains("simulated", html);
        Assert.Contains("<form id=\"checkout-form\" method=\"post\"", html); // plain form post, works without JS
        Assert.Contains("name=\"key\"", html);
        Assert.Contains("/js/checkout.js", html);
        Assert.DoesNotContain("<script>", html); // no inline script (CSP)
    }

    // ---------- reports, CSV ----------

    [Fact]
    public async Task Report_counts_attendee_list_and_csv_are_limited_to_own_events()
    {
        var o = await NewOrgAsync("rep", capacity: 5);
        var other = await NewOrgAsync("rep-x");
        var (a, _, attEmail) = await NewAttendeeAsync("rep-a", "Rita");
        var i1 = await BuyOneAsync(a, o); var i2 = await BuyOneAsync(a, o); var i3 = await BuyOneAsync(a, o);
        await a.PostFormAsync($"/tickets/{i3}/refund", new(), "/my/tickets");
        Assert.Equal("OK", await ScanResultAsync(_f.NewClient(), Mint(o.Id, Roles.Organiser, o.Id), i1, o.Event.Id));

        var org = await _f.LoginAsync(o.Email);
        var html = await org.GetStringAsync($"/organiser/events/{o.Event.Id}/report");
        Assert.Contains("id=\"r-sold\">2<", html);
        Assert.Contains("id=\"r-refunded\">1<", html);
        Assert.Contains("id=\"r-checkedin\">1<", html);
        Assert.Contains("id=\"r-remaining\">3 ", html);
        Assert.Contains("Rita", html);
        Assert.DoesNotContain(attEmail, html); // no attendee e-mail addresses in the list

        var csv = await org.GetAsync($"/organiser/events/{o.Event.Id}/report.csv");
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
        Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
        var text = await csv.Content.ReadAsStringAsync();
        Assert.StartsWith("Name,Ticket type,Status,Checked in at (UTC)\r\n", text);
        Assert.Contains("Rita,GA,CheckedIn,", text);
        Assert.Contains("Rita,GA,Refunded,", text);
        Assert.DoesNotContain("@", text);
        _ = i2;

        Assert.Equal(HttpStatusCode.NotFound, (await org.GetAsync($"/organiser/events/{other.Event.Id}/report")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await org.GetAsync($"/organiser/events/{other.Event.Id}/report.csv")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await a.GetAsync($"/organiser/events/{o.Event.Id}/report.csv")).StatusCode); // attendee: access denied
        Assert.Equal(HttpStatusCode.Redirect, (await _f.NewClient().GetAsync($"/organiser/events/{o.Event.Id}/report.csv")).StatusCode); // anonymous: login
    }

    [Fact]
    public async Task Csv_export_neutralises_formula_injection()
    {
        var o = await NewOrgAsync("csv", capacity: 20);
        var names = new[] { "=1+1", "+SUM(A1)", "-2", "@cmd", "\tTabbed", "\rCarriage", "Say \"hi\", ok", "Normal" };
        foreach (var n in names)
        {
            var (c, _, _) = await NewAttendeeAsync("csv", n);
            await BuyOneAsync(c, o);
        }
        var org = await _f.LoginAsync(o.Email);
        var text = await org.GetStringAsync($"/organiser/events/{o.Event.Id}/report.csv");
        foreach (var bad in new[] { "=1+1", "+SUM(A1)", "-2", "@cmd" })
        {
            Assert.Contains("'" + bad + ",GA,", text);
            Assert.DoesNotContain("\r\n" + bad, text);
        }
        Assert.Contains("'\tTabbed,GA,", text);
        Assert.Contains("\"'\rCarriage\",GA,", text);
        Assert.Contains("\"Say \"\"hi\"\", ok\",GA,", text);
        Assert.Contains("\r\nNormal,GA,", text);
        foreach (var line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1))
            Assert.DoesNotContain(line[0], "=+-@\t\r");
        // unit level
        Assert.Equal("'=A1", OrderQueryService.Cell("=A1"));
        Assert.Equal("plain", OrderQueryService.Cell("plain"));
        Assert.Equal("a-b", OrderQueryService.Cell("a-b"));
        Assert.Equal("", OrderQueryService.Cell(null));
    }

    // ---------- stage-1 holes ----------

    [Fact]
    public async Task Stage1_holes_are_closed_health_exists_events_api_is_public_and_published_only()
    {
        var o = await NewOrgAsync("holes");
        var hidden = await NewOrgAsync("holes-hidden", publish: false);
        var c = _f.NewClient();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/health")).StatusCode);
        var orders = await c.PostAsync("/api/orders", new StringContent("{\"ticketTypeId\":" + o.TypeId + ",\"quantity\":1}", Encoding.UTF8, "application/json"));
        Assert.Contains(orders.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.Empty(await TicketIdsAsync(o.Event.Id));
        var events = await c.GetStringAsync("/api/events");
        Assert.Contains(o.Event.Name, events);
        Assert.DoesNotContain(hidden.Event.Name, events);
        Assert.Equal(HttpStatusCode.Redirect, (await c.GetAsync("/my/tickets")).StatusCode);
    }

    [Fact]
    public async Task My_tickets_is_attendee_only_and_shows_only_own_orders()
    {
        var o = await NewOrgAsync("mine");
        var (a, _, _) = await NewAttendeeAsync("mine-a");
        var (b, _, _) = await NewAttendeeAsync("mine-b");
        var id = await BuyOneAsync(a, o);
        Assert.Contains(id, await a.GetStringAsync("/my/tickets"));
        Assert.DoesNotContain(id, await b.GetStringAsync("/my/tickets"));
        var org = await _f.LoginAsync(o.Email);
        Assert.Equal(HttpStatusCode.Redirect, (await org.GetAsync("/my/tickets")).StatusCode);
        // someone else's order confirmation is 404
        var key = await _f.WithDbAsync(db => db.Tickets.Where(t => t.PublicId == id).Select(t => t.Order!.IdempotencyKey).SingleAsync());
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync($"/orders/{key}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync($"/orders/{key}")).StatusCode);
    }

    [Fact]
    public async Task Scanner_page_and_vendored_library_are_served_with_licence()
    {
        var o = await NewOrgAsync("page");
        var c = await _f.LoginAsync(o.Email);
        var html = await c.GetStringAsync("/scan");
        Assert.Contains("/lib/html5-qrcode/html5-qrcode.min.js", html);
        Assert.Contains("id=\"manual-id\"", html);
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain(" style=", html);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/lib/html5-qrcode/html5-qrcode.min.js")).StatusCode);
        // The extension-less LICENSE file is not served over HTTP (unknown MIME type); check it on disk instead.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EventPass.sln"))) dir = dir.Parent;
        Assert.Contains("Apache License", File.ReadAllText(Path.Combine(dir!.FullName, "src/EventPass.Web/wwwroot/lib/html5-qrcode/LICENSE")));
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/js/scan.js")).StatusCode);
    }
}

