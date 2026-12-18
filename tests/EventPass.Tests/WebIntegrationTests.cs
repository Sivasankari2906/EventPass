using System.Net;
using EventPass.Core.Entities;
using EventPass.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace EventPass.Tests;

public static class Loc
{
    public static string Path(HttpResponseMessage r) => new Uri(new Uri("http://localhost"), r.Headers.Location!.OriginalString).AbsolutePath;
}

public class AccountTests : IClassFixture<EventPassFactory>
{
    private static string LocPath(HttpResponseMessage r) => Loc.Path(r);
    private readonly EventPassFactory _f;
    public AccountTests(EventPassFactory f) => _f = f;

    [Fact]
    public async Task Register_attendee_then_logout_and_login()
    {
        var c = _f.NewClient();
        var email = "att1@example.test";
        var r = await c.PostFormAsync("/account/register", new() { ["Email"] = email, ["Password"] = EventPassFactory.StrongPassword, ["ConfirmPassword"] = EventPassFactory.StrongPassword, ["AccountType"] = "Attendee" });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal(new[] { Roles.Attendee }, await _f.RolesOfAsync(email));
        Assert.Contains("att1@example.test", await c.GetStringAsync("/"));        // signed in after registering

        var lo = await c.PostFormAsync("/account/logout", new(), "/");
        Assert.Equal(HttpStatusCode.Redirect, lo.StatusCode);
        Assert.DoesNotContain("att1@example.test", await c.GetStringAsync("/"));

        var c2 = await _f.LoginAsync(email);
        Assert.Contains("att1@example.test", await c2.GetStringAsync("/"));
    }

    [Fact]
    public async Task Register_organiser_gets_organiser_role_and_can_open_organiser_area()
    {
        var c = _f.NewClient();
        var r = await c.PostFormAsync("/account/register", new() { ["Email"] = "org1@example.test", ["Password"] = EventPassFactory.StrongPassword, ["ConfirmPassword"] = EventPassFactory.StrongPassword, ["AccountType"] = "Organiser" });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal(new[] { Roles.Organiser }, await _f.RolesOfAsync("org1@example.test"));
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/organiser/events")).StatusCode);
    }

    [Theory]
    [InlineData("DoorStaff")]
    [InlineData("2")]
    [InlineData("99")]
    public async Task Register_cannot_choose_door_staff(string accountType)
    {
        var c = _f.NewClient();
        var email = $"sneaky{accountType}@example.test";
        var r = await c.PostFormAsync("/account/register", new() { ["Email"] = email, ["Password"] = EventPassFactory.StrongPassword, ["ConfirmPassword"] = EventPassFactory.StrongPassword, ["AccountType"] = accountType }, "/account/register");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);   // form redisplayed with an error
        Assert.Null(await _f.FindUserAsync(email));
    }

    [Theory]
    [InlineData("Short1!a", "Passwords must be at least 12 characters")]
    [InlineData("alllowercase123!", "uppercase")]
    [InlineData("ALLUPPERCASE123!", "lowercase")]
    [InlineData("NoDigitsHere!!!!", "digit")]
    [InlineData("NoSymbols123456A", "non alphanumeric")]
    public async Task Weak_passwords_are_rejected_with_message(string pw, string expectedFragment)
    {
        var c = _f.NewClient();
        var email = $"weak{Math.Abs(pw.GetHashCode())}@example.test";
        var r = await c.PostFormAsync("/account/register", new() { ["Email"] = email, ["Password"] = pw, ["ConfirmPassword"] = pw, ["AccountType"] = "Attendee" }, "/account/register");
        var body = await r.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains(expectedFragment, body, StringComparison.OrdinalIgnoreCase);
        Assert.Null(await _f.FindUserAsync(email));
        Assert.DoesNotContain(pw, body);   // the password is never echoed back
    }

    [Fact]
    public async Task Wrong_password_shows_generic_error()
    {
        await _f.CreateUserAsync("generic@example.test", Roles.Attendee);
        var c = _f.NewClient();
        var r = await c.PostFormAsync("/account/login", new() { ["Email"] = "generic@example.test", ["Password"] = "Wrong-Passw0rd!!" }, "/account/login");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("Invalid e-mail or password.", await r.Content.ReadAsStringAsync());
        var unknown = await c.PostFormAsync("/account/login", new() { ["Email"] = "nobody@example.test", ["Password"] = "Wrong-Passw0rd!!" }, "/account/login");
        Assert.Contains("Invalid e-mail or password.", await unknown.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Lockout_after_repeated_bad_passwords_even_with_correct_password()
    {
        var email = "lock@example.test";
        await _f.CreateUserAsync(email, Roles.Attendee);
        var c = _f.NewClient();
        for (var i = 0; i < 5; i++)
        {
            var bad = await c.PostFormAsync("/account/login", new() { ["Email"] = email, ["Password"] = "Wrong-Passw0rd!!" }, "/account/login");
            Assert.Equal(HttpStatusCode.OK, bad.StatusCode);
        }
        var locked = await c.PostFormAsync("/account/login", new() { ["Email"] = email, ["Password"] = EventPassFactory.StrongPassword }, "/account/login");
        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);   // no redirect: login refused
        Assert.Contains("Invalid e-mail or password.", await locked.Content.ReadAsStringAsync()); // stage 2C (#5): lockout is not revealed
        var user = await _f.FindUserAsync(email);
        Assert.True(user!.LockoutEnd > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Post_without_antiforgery_token_is_rejected()
    {
        var c = _f.NewClient();
        await c.GetAsync("/account/login"); // obtains the antiforgery cookie, but we omit the form token
        var r = await c.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["Email"] = "x@example.test", ["Password"] = "x" }));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var r2 = await _f.NewClient().PostAsync("/account/register", new FormUrlEncodedContent(new Dictionary<string, string> { ["Email"] = "csrf@example.test", ["Password"] = EventPassFactory.StrongPassword, ["ConfirmPassword"] = EventPassFactory.StrongPassword, ["AccountType"] = "Attendee" }));
        Assert.Equal(HttpStatusCode.BadRequest, r2.StatusCode);
        Assert.Null(await _f.FindUserAsync("csrf@example.test"));
    }

    [Fact]
    public async Task Passwords_and_emails_never_reach_logs()
    {
        var c = _f.NewClient();
        const string pw = "Log-Check!Passw0rd#9";
        await c.PostFormAsync("/account/register", new() { ["Email"] = "logcheck@example.test", ["Password"] = pw, ["ConfirmPassword"] = pw, ["AccountType"] = "Attendee" });
        await c.PostFormAsync("/account/login", new() { ["Email"] = "logcheck@example.test", ["Password"] = "Bad-Passw0rd!!!!" }, "/account/login");
        var all = string.Join("\n", _f.Logs.Snapshot());
        Assert.DoesNotContain(pw, all);
        Assert.DoesNotContain("Bad-Passw0rd", all);
        Assert.DoesNotContain("logcheck@example.test", all);
    }

    [Fact]
    public async Task Login_return_url_must_be_local()
    {
        await _f.CreateUserAsync("redir@example.test", Roles.Attendee);
        var c = _f.NewClient();
        var token = await c.TokenFromAsync("/account/login");
        var r = await c.PostAsync("/account/login?returnUrl=https%3A%2F%2Fevil.example%2F", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["Email"] = "redir@example.test", ["Password"] = EventPassFactory.StrongPassword, ["__RequestVerificationToken"] = token }));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/", LocPath(r));
    }
}

public class OrganiserAreaTests : IClassFixture<EventPassFactory>
{
    private static string LocPath(HttpResponseMessage r) => Loc.Path(r);
    private readonly EventPassFactory _f;
    public OrganiserAreaTests(EventPassFactory f) => _f = f;

    [Theory]
    [InlineData("/organiser/events")]
    [InlineData("/organiser/events/create")]
    [InlineData("/organiser/doorstaff")]
    public async Task Anonymous_is_redirected_to_login(string path)
    {
        var r = await _f.NewClient().GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.StartsWith("/account/login", LocPath(r));
    }

    [Theory]
    [InlineData("Attendee")]
    [InlineData("DoorStaff")]
    public async Task Non_organiser_roles_are_denied(string role)
    {
        var email = $"{role.ToLowerInvariant()}-denied@example.test";
        var orgId = await _f.CreateUserAsync($"owner-{role}@example.test", Roles.Organiser);
        await _f.CreateUserAsync(email, role, role == Roles.DoorStaff ? orgId : null);
        var c = await _f.LoginAsync(email);
        foreach (var path in new[] { "/organiser/events", "/organiser/events/create", "/organiser/doorstaff" })
        {
            var r = await c.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            Assert.StartsWith("/account/accessdenied", LocPath(r));
        }
        var post = await c.PostFormAsync("/organiser/events/create", EventFields("Nope", "2031-01-01T10:00", "2031-01-01T12:00"), "/");
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.StartsWith("/account/accessdenied", LocPath(post));
        Assert.Empty(await _f.WithDbAsync(db => db.Events.Where(e => e.Name == "Nope").ToListAsync()));
    }

    private static Dictionary<string, string> EventFields(string name, string start, string end, string tz = "UTC") => HttpExtensions.EventFields(name, start, end, tz);

    [Fact]
    public async Task Organiser_creates_edits_publishes_and_unpublishes()
    {
        var orgId = await _f.CreateUserAsync("flow@example.test", Roles.Organiser);
        var c = await _f.LoginAsync("flow@example.test");

        var create = await c.PostFormAsync("/organiser/events/create", EventFields("Flow Fest", "2031-05-01T18:00", "2031-05-01T22:00", "Europe/London"));
        Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);
        var ev = (await _f.Service<CatalogService>().ListOwnEventsAsync(orgId)).Single();
        Assert.Matches("^flow-fest-[0-9a-f]{6}$", ev.Slug!); // stage 2C (#12): always a random suffix
        Assert.False(ev.IsPublished);
        Assert.Equal(new DateTime(2031, 5, 1, 17, 0, 0), ev.StartsAtUtc);   // London BST -> UTC
        Assert.Equal("Europe/London", ev.TimeZoneId);

        var edit = await c.PostFormAsync($"/organiser/events/{ev.Id}/edit", EventFields("Flow Fest 2", "2031-05-01T19:00", "2031-05-01T23:00", "Europe/London"), $"/organiser/events/{ev.Id}/edit");
        Assert.Equal(HttpStatusCode.Redirect, edit.StatusCode);
        Assert.Equal("Flow Fest 2", (await _f.Service<CatalogService>().GetOwnEventAsync(orgId, ev.Id))!.Name);

        Assert.Equal(HttpStatusCode.NotFound, (await _f.NewClient().GetAsync($"/e/{ev.Slug}")).StatusCode);   // draft
        var pub = await c.PostFormAsync($"/organiser/events/{ev.Id}/publish", new(), "/organiser/events");
        Assert.Equal(HttpStatusCode.Redirect, pub.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _f.NewClient().GetAsync($"/e/{ev.Slug}")).StatusCode);
        var unpub = await c.PostFormAsync($"/organiser/events/{ev.Id}/unpublish", new(), "/organiser/events");
        Assert.Equal(HttpStatusCode.Redirect, unpub.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _f.NewClient().GetAsync($"/e/{ev.Slug}")).StatusCode);
    }

    [Fact]
    public async Task Validation_errors_are_shown_and_nothing_is_saved()
    {
        var orgId = await _f.CreateUserAsync("valid@example.test", Roles.Organiser);
        var c = await _f.LoginAsync("valid@example.test");
        var r = await c.PostFormAsync("/organiser/events/create", EventFields("", "2031-05-01T18:00", "2031-05-01T22:00"), "/organiser/events/create");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("The Name field is required.", await r.Content.ReadAsStringAsync());
        // MVC runs IValidatableObject.Validate only once property-level validation passes, hence a separate request.
        var r2 = await c.PostFormAsync("/organiser/events/create", EventFields("Backwards", "2031-05-01T22:00", "2031-05-01T18:00"), "/organiser/events/create");
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        Assert.Contains("The event must end after it starts.", await r2.Content.ReadAsStringAsync());
        Assert.Empty(await _f.Service<CatalogService>().ListOwnEventsAsync(orgId));

        var tooLong = await c.PostFormAsync("/organiser/events/create", EventFields(new string('x', 121), "2031-05-01T18:00", "2031-05-01T22:00"), "/organiser/events/create");
        Assert.Contains("maximum length of 120", await tooLong.Content.ReadAsStringAsync());
        var badZone = await c.PostFormAsync("/organiser/events/create", EventFields("Zone", "2031-05-01T18:00", "2031-05-01T22:00", "Mars/Olympus"), "/organiser/events/create");
        Assert.Contains("Unknown time zone id.", await badZone.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Organiser_cannot_touch_another_organisers_event()
    {
        var a = await _f.CreateUserAsync("ownerA@example.test", Roles.Organiser);
        await _f.CreateUserAsync("ownerB@example.test", Roles.Organiser);
        var ev = await _f.CreateEventAsync(a, "A Private Event", publish: false);
        var type = await AddTypeAsync(a, ev.Id, 10);
        var b = await _f.LoginAsync("ownerB@example.test");

        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync($"/organiser/events/{ev.Id}/edit")).StatusCode);
        var edit = await b.PostFormAsync($"/organiser/events/{ev.Id}/edit", EventFields("Hijacked", "2031-05-01T18:00", "2031-05-01T22:00"), "/organiser/events/create");
        Assert.Equal(HttpStatusCode.NotFound, edit.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostFormAsync($"/organiser/events/{ev.Id}/publish", new(), "/organiser/events")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync($"/organiser/events/{ev.Id}/tickets")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync($"/organiser/events/{ev.Id}/tickets/{type}/edit")).StatusCode);
        var tt = await b.PostFormAsync($"/organiser/events/{ev.Id}/tickets/{type}/edit", new() { ["Name"] = "Hijack", ["Price"] = "1", ["Capacity"] = "99" }, "/organiser/events/create");
        Assert.Equal(HttpStatusCode.NotFound, tt.StatusCode);
        var add = await b.PostFormAsync($"/organiser/events/{ev.Id}/tickets", new() { ["Name"] = "Extra", ["Price"] = "1", ["Capacity"] = "99" }, "/organiser/events/create");
        Assert.Equal(HttpStatusCode.NotFound, add.StatusCode);

        var after = (await _f.Service<CatalogService>().GetOwnEventAsync(a, ev.Id))!;
        Assert.Equal("A Private Event", after.Name);
        Assert.False(after.IsPublished);
        Assert.Single(after.TicketTypes);
        Assert.Equal(10, after.TicketTypes[0].Capacity);
        Assert.DoesNotContain("A Private Event", await (await b.GetAsync("/organiser/events")).Content.ReadAsStringAsync());
    }

    private async Task<int> AddTypeAsync(string organiserId, int eventId, int capacity)
    {
        var cat = _f.Service<CatalogService>();
        Assert.Equal(TicketTypeOutcome.Ok, await cat.CreateTicketTypeAsync(organiserId, eventId, new() { Name = "GA", Price = 10, Capacity = capacity }));
        return (await cat.GetOwnEventAsync(organiserId, eventId))!.TicketTypes.Last().Id;
    }

    [Fact]
    public async Task Ticket_type_create_and_capacity_floor_via_forms()
    {
        var orgId = await _f.CreateUserAsync("tickets@example.test", Roles.Organiser);
        var ev = await _f.CreateEventAsync(orgId, "Ticket Fest", publish: false);
        var c = await _f.LoginAsync("tickets@example.test");

        var bad = await c.PostFormAsync($"/organiser/events/{ev.Id}/tickets", new() { ["Name"] = "", ["Price"] = "-5", ["Capacity"] = "0" }, $"/organiser/events/{ev.Id}/tickets");
        var badBody = await bad.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, bad.StatusCode);
        Assert.Contains("Capacity must be between 1 and 100000.", badBody);
        Assert.Contains("Price must be between 0 and 100000.", badBody);

        var ok = await c.PostFormAsync($"/organiser/events/{ev.Id}/tickets", new() { ["Name"] = "GA", ["Price"] = "12.50", ["Capacity"] = "10" }, $"/organiser/events/{ev.Id}/tickets");
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        var typeId = (await _f.Service<CatalogService>().GetOwnEventAsync(orgId, ev.Id))!.TicketTypes.Single().Id;

        await _f.Service<CatalogService>().SetPublishedAsync(orgId, ev.Id, true); // stage 2C (#3): only published events can be reserved
        Assert.Equal(ReserveStatus.Ok, (await _f.Service<TicketingService>().ReserveAndIssueAsync(typeId, 7)).Status);
        var shrink = await c.PostFormAsync($"/organiser/events/{ev.Id}/tickets/{typeId}/edit", new() { ["Name"] = "GA", ["Price"] = "12.50", ["Capacity"] = "6" }, $"/organiser/events/{ev.Id}/tickets/{typeId}/edit");
        Assert.Equal(HttpStatusCode.OK, shrink.StatusCode);
        Assert.Contains("Capacity cannot be lower than the number of tickets already sold.", await shrink.Content.ReadAsStringAsync());
        Assert.Equal(10, (await _f.Service<CatalogService>().GetOwnTicketTypeAsync(orgId, ev.Id, typeId))!.Capacity);

        var grow = await c.PostFormAsync($"/organiser/events/{ev.Id}/tickets/{typeId}/edit", new() { ["Name"] = "GA", ["Price"] = "12.50", ["Capacity"] = "7" }, $"/organiser/events/{ev.Id}/tickets/{typeId}/edit");
        Assert.Equal(HttpStatusCode.Redirect, grow.StatusCode);
        Assert.Equal(7, (await _f.Service<CatalogService>().GetOwnTicketTypeAsync(orgId, ev.Id, typeId))!.Capacity);
    }

    [Fact]
    public async Task Organiser_creates_door_staff_linked_to_them()
    {
        var orgId = await _f.CreateUserAsync("boss@example.test", Roles.Organiser);
        var otherId = await _f.CreateUserAsync("boss2@example.test", Roles.Organiser);
        var mine = await _f.CreateEventAsync(orgId, "Boss Event", publish: true);
        var theirs = await _f.CreateEventAsync(otherId, "Other Event", publish: true);
        var c = await _f.LoginAsync("boss@example.test");

        var weak = await c.PostFormAsync("/organiser/doorstaff/create", new() { ["Email"] = "gate0@example.test", ["InitialPassword"] = "weak" }, "/organiser/doorstaff/create");
        Assert.Equal(HttpStatusCode.OK, weak.StatusCode);
        Assert.Null(await _f.FindUserAsync("gate0@example.test"));

        var ok = await c.PostFormAsync("/organiser/doorstaff/create", new() { ["Email"] = "gate1@example.test", ["InitialPassword"] = EventPassFactory.StrongPassword }, "/organiser/doorstaff/create");
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        var staff = (await _f.FindUserAsync("gate1@example.test"))!;
        Assert.Equal(orgId, staff.OrganiserId);
        Assert.Equal(new[] { Roles.DoorStaff }, await _f.RolesOfAsync("gate1@example.test"));
        Assert.Contains("gate1@example.test", await (await c.GetAsync("/organiser/doorstaff")).Content.ReadAsStringAsync());
        Assert.DoesNotContain("gate1@example.test", await (await (await _f.LoginAsync("boss2@example.test")).GetAsync("/organiser/doorstaff")).Content.ReadAsStringAsync());

        var cat = _f.Service<CatalogService>();
        Assert.True(await cat.DoorStaffMayScanAsync(staff.Id, mine.Id));
        Assert.False(await cat.DoorStaffMayScanAsync(staff.Id, theirs.Id));
        var login = await _f.LoginAsync("gate1@example.test");            // initial password works
        Assert.Equal(HttpStatusCode.Redirect, (await login.GetAsync("/organiser/events")).StatusCode);   // but no organiser pages
    }

    [Fact]
    public async Task Audit_filter_logs_organiser_actions_without_personal_data()
    {
        var orgId = await _f.CreateUserAsync("audit@example.test", Roles.Organiser);
        var c = await _f.LoginAsync("audit@example.test");
        await c.GetAsync("/organiser/events");
        await c.PostFormAsync("/organiser/events/create", EventFields("Secret Launch Party", "2031-05-01T18:00", "2031-05-01T22:00"));
        var lines = _f.Logs.Snapshot().Where(m => m.Contains("AUDIT organiser-action")).ToList();
        Assert.Contains(lines, l => l.Contains("OrganiserEvents.Index") && l.Contains("GET"));
        Assert.Contains(lines, l => l.Contains("OrganiserEvents.Create") && l.Contains("POST") && l.Contains("RedirectToActionResult"));
        foreach (var l in lines)
        {
            Assert.DoesNotContain("audit@example.test", l);
            Assert.DoesNotContain("Secret Launch Party", l);
            Assert.DoesNotContain(orgId, l);                 // raw user id is not logged either, only a short hash
        }
    }
}

public class PublicPageTests : IClassFixture<EventPassFactory>
{
    private readonly EventPassFactory _f;
    public PublicPageTests(EventPassFactory f) => _f = f;

    [Fact]
    public async Task Home_lists_only_published_future_events_and_search_filters()
    {
        var org = await _f.CreateUserAsync("pub@example.test", Roles.Organiser);
        await _f.CreateEventAsync(org, "Visible Jazz Night", publish: true);
        await _f.CreateEventAsync(org, "Hidden Draft Night", publish: false);
        await _f.CreateEventAsync(org, "Old Jazz Night", publish: true, startsIn: TimeSpan.FromDays(-10), length: TimeSpan.FromHours(2));
        await _f.CreateEventAsync(org, "Visible Opera", publish: true);
        var c = _f.NewClient();
        var home = await c.GetStringAsync("/");
        Assert.Contains("Visible Jazz Night", home);
        Assert.Contains("Visible Opera", home);
        Assert.DoesNotContain("Hidden Draft Night", home);
        Assert.DoesNotContain("Old Jazz Night", home);
        var search = await c.GetStringAsync("/?q=jazz");
        Assert.Contains("Visible Jazz Night", search);
        Assert.DoesNotContain("Visible Opera", search);
        Assert.DoesNotContain("Old Jazz Night", search);
    }

    [Fact]
    public async Task Detail_shows_ticket_types_remaining_and_sale_state()
    {
        var org = await _f.CreateUserAsync("detail@example.test", Roles.Organiser);
        var ev = await _f.CreateEventAsync(org, "Detail Gala", publish: true, startsIn: TimeSpan.FromDays(10));
        var cat = _f.Service<CatalogService>();
        var open = ev.StartsAtUtc.AddDays(-9);   // 1 day from now
        await cat.CreateTicketTypeAsync(org, ev.Id, new() { Name = "OnSaleType", Price = 5, Capacity = 10 });
        await cat.CreateTicketTypeAsync(org, ev.Id, new() { Name = "FutureType", Price = 5, Capacity = 10, SalesStartLocal = open });
        await cat.CreateTicketTypeAsync(org, ev.Id, new() { Name = "EndedType", Price = 5, Capacity = 10, SalesStartLocal = DateTime.UtcNow.AddDays(-5), SalesEndLocal = DateTime.UtcNow.AddDays(-4) });
        await cat.CreateTicketTypeAsync(org, ev.Id, new() { Name = "SoldOutType", Price = 5, Capacity = 2 });
        var types = (await cat.GetOwnEventAsync(org, ev.Id))!.TicketTypes;
        await _f.Service<TicketingService>().ReserveAndIssueAsync(types.Single(t => t.Name == "OnSaleType").Id, 3);
        await _f.Service<TicketingService>().ReserveAndIssueAsync(types.Single(t => t.Name == "SoldOutType").Id, 2);

        var html = await _f.NewClient().GetStringAsync($"/e/{ev.Slug}");
        string Row(string name) { var i = html.IndexOf(name, StringComparison.Ordinal); return html[i..html.IndexOf("</tr>", i, StringComparison.Ordinal)]; }
        Assert.Contains("7 / 10", Row("OnSaleType"));
        Assert.Contains("On sale", Row("OnSaleType"));
        Assert.Contains("Not yet on sale", Row("FutureType"));
        Assert.Contains("Sales ended", Row("EndedType"));
        Assert.Contains("0 / 2", Row("SoldOutType"));
        Assert.Contains("Sold out", Row("SoldOutType"));
    }

    [Fact]
    public async Task Unpublished_event_is_404_for_everyone_but_its_organiser()
    {
        var a = await _f.CreateUserAsync("hideA@example.test", Roles.Organiser);
        await _f.CreateUserAsync("hideB@example.test", Roles.Organiser);
        await _f.CreateUserAsync("hideAtt@example.test", Roles.Attendee);
        var ev = await _f.CreateEventAsync(a, "Stealth Show", publish: false);
        var url = $"/e/{ev.Slug}";

        Assert.Equal(HttpStatusCode.NotFound, (await _f.NewClient().GetAsync(url)).StatusCode);                              // anonymous
        Assert.Equal(HttpStatusCode.NotFound, (await (await _f.LoginAsync("hideAtt@example.test")).GetAsync(url)).StatusCode); // attendee
        Assert.Equal(HttpStatusCode.NotFound, (await (await _f.LoginAsync("hideB@example.test")).GetAsync(url)).StatusCode);   // other organiser
        var own = await (await _f.LoginAsync("hideA@example.test")).GetAsync(url);                                            // owner
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Contains("Unpublished", await own.Content.ReadAsStringAsync());

        Assert.DoesNotContain("Stealth Show", await _f.NewClient().GetStringAsync("/"));
        Assert.DoesNotContain("Stealth Show", await _f.NewClient().GetStringAsync("/api/events"));
        Assert.Equal(HttpStatusCode.NotFound, (await _f.NewClient().GetAsync("/e/does-not-exist")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _f.NewClient().GetAsync("/e/Bad_Slug!")).StatusCode);   // rejected by the slug route constraint
    }

    [Fact]
    public async Task Security_headers_are_present_and_csp_allows_only_self()
    {
        foreach (var path in new[] { "/", "/account/login", "/e/none", "/css/site.css" })
        {
            var r = await _f.NewClient().GetAsync(path);
            Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
            Assert.Equal("no-referrer", r.Headers.GetValues("Referrer-Policy").Single());
            var csp = r.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("script-src 'self'", csp);
            Assert.Contains("style-src 'self'", csp);
            Assert.Contains("default-src 'self'", csp);
            Assert.DoesNotContain("unsafe-inline", csp);
            Assert.DoesNotContain("unsafe-eval", csp);
            Assert.DoesNotContain("*", csp);
        }
    }

    [Fact]
    public async Task Pages_contain_no_inline_script_or_style_that_the_csp_would_block()
    {
        foreach (var path in new[] { "/", "/account/login", "/account/register" })
        {
            var html = await _f.NewClient().GetStringAsync(path);
            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<style", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(" style=\"", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(" onclick=", html, StringComparison.OrdinalIgnoreCase);
        }
    }
}

public class SeedTests
{
    [Fact]
    public async Task Development_seed_runs_with_password_from_config_and_does_not_log_it()
    {
        const string pw = "Seed-Only!Passw0rd#42";
        using var f = new EventPassFactory { SeedPassword = pw };
        f.NewClient(); // starts the host
        var org = await f.FindUserAsync("organiser@eventpass.test");
        Assert.NotNull(org);
        Assert.NotNull(await f.FindUserAsync("attendee@eventpass.test"));
        var door = await f.FindUserAsync("door@eventpass.test");
        Assert.Equal(org!.Id, door!.OrganiserId);
        Assert.Equal(new[] { Roles.Organiser }, await f.RolesOfAsync("organiser@eventpass.test"));
        Assert.Equal(new[] { Roles.DoorStaff }, await f.RolesOfAsync("door@eventpass.test"));
        var events = await f.Service<CatalogService>().ListOwnEventsAsync(org.Id);
        Assert.Equal(2, events.Count);
        Assert.Equal(1, events.Count(e => e.IsPublished));
        Assert.DoesNotContain(pw, string.Join("\n", f.Logs.Snapshot()));
        var c = await f.LoginAsync("organiser@eventpass.test", pw);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/organiser/events")).StatusCode);
    }

    [Fact]
    public async Task Development_without_seed_password_seeds_nothing()
    {
        using var f = new EventPassFactory();
        f.NewClient();
        Assert.Null(await f.FindUserAsync("organiser@eventpass.test"));
        Assert.Contains(f.Logs.Snapshot(), m => m.Contains("Dev seed skipped"));
    }

    [Fact]
    public async Task Production_never_seeds_even_if_password_is_set()
    {
        using var f = new EventPassFactory { Environment = "Production", SeedPassword = "Seed-Only!Passw0rd#42" };
        f.NewClient(new Uri("https://example.test"));
        Assert.Null(await f.FindUserAsync("organiser@eventpass.test"));
    }

    [Fact]
    public async Task Production_redirects_http_to_https_and_sends_hsts()
    {
        using var f = new EventPassFactory { Environment = "Production", HttpsPort = "443" };
        var http = await f.NewClient(new Uri("http://example.test")).GetAsync("/");
        Assert.Equal(HttpStatusCode.TemporaryRedirect, http.StatusCode);
        Assert.StartsWith("https://example.test", http.Headers.Location!.OriginalString);
        var https = await f.NewClient(new Uri("https://example.test")).GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, https.StatusCode);
        Assert.Contains("max-age=", https.Headers.GetValues("Strict-Transport-Security").Single());
    }

    [Fact]
    public async Task Development_does_not_redirect_to_https()
    {
        using var f = new EventPassFactory { HttpsPort = "443" };
        var r = await f.NewClient().GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.False(r.Headers.Contains("Strict-Transport-Security"));
    }
}
