using System.ComponentModel.DataAnnotations;
using EventPass.Core.Entities;
using EventPass.Core.Models;
using EventPass.Core.Services;

namespace EventPass.Tests;

public class DomainRuleTests
{
    private static readonly DateTime Now = new(2030, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(10, 10, true)]
    [InlineData(11, 10, true)]
    [InlineData(9, 10, false)]
    [InlineData(0, 0, false)]   // capacity must be at least 1
    [InlineData(1, 0, true)]
    public void Capacity_floor(int newCapacity, int sold, bool allowed) =>
        Assert.Equal(allowed, DomainRules.IsCapacityAllowed(newCapacity, sold));

    [Fact]
    public void Sale_window_states()
    {
        var start = Now; var end = Now.AddHours(1);
        Assert.Equal(SaleState.NotYetOnSale, DomainRules.GetSaleState(start, end, 10, 0, Now.AddTicks(-1)));
        Assert.Equal(SaleState.OnSale, DomainRules.GetSaleState(start, end, 10, 0, Now));               // start inclusive
        Assert.Equal(SaleState.OnSale, DomainRules.GetSaleState(start, end, 10, 9, end.AddTicks(-1)));
        Assert.Equal(SaleState.SaleEnded, DomainRules.GetSaleState(start, end, 10, 0, end));             // end exclusive
        Assert.Equal(SaleState.SoldOut, DomainRules.GetSaleState(start, end, 10, 10, Now.AddMinutes(1)));
        Assert.Equal(SaleState.OnSale, DomainRules.GetSaleState(null, null, 10, 0, Now));                // open-ended
        Assert.Equal(SaleState.NotYetOnSale, DomainRules.GetSaleState(start, end, 10, 10, Now.AddTicks(-1))); // window wins before it opens
    }

    [Fact]
    public void Remaining_never_negative() => Assert.Equal(0, DomainRules.Remaining(5, 9));

    [Theory]
    [InlineData("Summer Fest 2030!", "summer-fest-2030")]
    [InlineData("  Café  Müller ", "cafe-muller")]
    [InlineData("!!!", "event")]
    [InlineData("", "event")]
    public void Slugify(string input, string expected) => Assert.Equal(expected, DomainRules.Slugify(input));

    [Theory]
    [InlineData("summer-fest", true)]
    [InlineData("Summer", false)]
    [InlineData("-a", false)]
    [InlineData("a--b", false)]
    [InlineData("a/b", false)]
    [InlineData("", false)]
    public void Slug_validity(string s, bool ok) => Assert.Equal(ok, DomainRules.IsValidSlug(s));

    private static List<ValidationResult> Validate(object o)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(o, new ValidationContext(o), results, validateAllProperties: true);
        return results;
    }

    private static EventForm GoodEvent() => new()
    {
        Name = "Fest", TimeZoneId = "Europe/London",
        StartLocal = new DateTime(2030, 7, 1, 18, 0, 0), EndLocal = new DateTime(2030, 7, 1, 22, 0, 0)
    };

    [Fact] public void Event_valid_passes() => Assert.Empty(Validate(GoodEvent()));

    [Fact]
    public void Event_end_must_be_after_start()
    {
        var f = GoodEvent(); f.EndLocal = f.StartLocal;
        Assert.Contains(Validate(f), r => r.ErrorMessage!.Contains("end after it starts"));
        f.EndLocal = f.StartLocal!.Value.AddMinutes(-1);
        Assert.Contains(Validate(f), r => r.ErrorMessage!.Contains("end after it starts"));
    }

    [Fact]
    public void Event_name_required_and_length_limited()
    {
        var f = GoodEvent(); f.Name = "  ";
        Assert.Contains(Validate(f), r => r.MemberNames.Contains(nameof(EventForm.Name)));
        f.Name = new string('x', 121);
        Assert.Contains(Validate(f), r => r.MemberNames.Contains(nameof(EventForm.Name)));
        f.Name = new string('x', 120);
        Assert.Empty(Validate(f));
    }

    [Fact]
    public void Event_description_and_venue_length_limits()
    {
        var f = GoodEvent(); f.Description = new string('d', 4001); f.Venue = new string('v', 201);
        var members = Validate(f).SelectMany(r => r.MemberNames).ToList();
        Assert.Contains(nameof(EventForm.Description), members);
        Assert.Contains(nameof(EventForm.Venue), members);
    }

    [Fact]
    public void Event_unknown_time_zone_rejected()
    {
        var f = GoodEvent(); f.TimeZoneId = "Mars/Olympus";
        Assert.Contains(Validate(f), r => r.MemberNames.Contains(nameof(EventForm.TimeZoneId)));
    }

    [Fact]
    public void Event_local_time_inside_dst_gap_rejected()
    {
        // 2030-03-31 01:30 does not exist in Europe/London (clocks go 01:00 -> 02:00).
        var f = GoodEvent(); f.StartLocal = new DateTime(2030, 3, 31, 1, 30, 0); f.EndLocal = new DateTime(2030, 3, 31, 5, 0, 0);
        Assert.Contains(Validate(f), r => r.ErrorMessage!.Contains("does not exist"));
    }

    [Fact]
    public void Event_local_converts_to_utc_using_zone()
    {
        var f = GoodEvent(); // 2030-07-01 18:00 London (BST, UTC+1)
        Assert.Equal(new DateTime(2030, 7, 1, 17, 0, 0), f.StartUtc());
    }

    [Fact]
    public void Ticket_type_validation()
    {
        var ok = new TicketTypeForm { Name = "GA", Price = 10.50m, Capacity = 5 };
        Assert.Empty(Validate(ok));
        Assert.NotEmpty(Validate(new TicketTypeForm { Name = "", Price = 1, Capacity = 5 }));
        Assert.NotEmpty(Validate(new TicketTypeForm { Name = "GA", Price = -1, Capacity = 5 }));
        Assert.NotEmpty(Validate(new TicketTypeForm { Name = "GA", Price = 1, Capacity = 0 }));
        Assert.NotEmpty(Validate(new TicketTypeForm { Name = "GA", Price = 1.005m, Capacity = 5 }));          // 3 decimals
        Assert.NotEmpty(Validate(new TicketTypeForm { Name = new string('n', 81), Price = 1, Capacity = 5 }));
        var t = new DateTime(2030, 1, 1, 10, 0, 0);
        Assert.NotEmpty(Validate(new TicketTypeForm { Name = "GA", Price = 1, Capacity = 5, SalesStartLocal = t, SalesEndLocal = t }));
        Assert.Empty(Validate(new TicketTypeForm { Name = "GA", Price = 1, Capacity = 5, SalesStartLocal = t, SalesEndLocal = t.AddHours(1) }));
    }

    [Fact]
    public void Register_form_never_allows_door_staff_or_unknown_roles()
    {
        Assert.Empty(Validate(new RegisterForm { Email = "a@b.test", Password = "x", ConfirmPassword = "x", AccountType = SelfRegisterRole.Organiser }));
        var bad = new RegisterForm { Email = "a@b.test", Password = "x", ConfirmPassword = "x", AccountType = (SelfRegisterRole)2 };
        Assert.Contains(Validate(bad), r => r.MemberNames.Contains(nameof(RegisterForm.AccountType)));
        Assert.DoesNotContain(Enum.GetNames<SelfRegisterRole>(), n => n == Roles.DoorStaff);
    }
}

public class CatalogServiceTests : IClassFixture<DbFixture>
{
    private readonly DbFixture _fx;
    public CatalogServiceTests(DbFixture fx) => _fx = fx;

    private CatalogService Catalog => new(_fx.Factory, _fx.Time);

    private async Task<string> NewUserAsync(string? organiserId = null)
    {
        var id = Guid.NewGuid().ToString();
        await using var db = await _fx.Factory.CreateDbContextAsync();
        db.Users.Add(new AppUser { Id = id, UserName = id, NormalizedUserName = id.ToUpperInvariant(), OrganiserId = organiserId });
        await db.SaveChangesAsync();
        return id;
    }

    private static EventForm Ev(string name = "Fest") => new()
    {
        Name = name, TimeZoneId = "UTC",
        StartLocal = DbFixture.T0.UtcDateTime.AddDays(1), EndLocal = DbFixture.T0.UtcDateTime.AddDays(1).AddHours(3)
    };

    [Fact]
    public async Task Slugs_are_unique_for_same_name()
    {
        var org = await NewUserAsync();
        var a = await Catalog.CreateEventAsync(org, Ev("Same Name"));
        var b = await Catalog.CreateEventAsync(org, Ev("Same Name"));
        Assert.Matches("^same-name-[0-9a-f]{6}$", a.Slug!); // stage 2C (#12): the suffix is always added
        Assert.NotEqual(a.Slug, b.Slug);
        Assert.Matches("^same-name-[0-9a-f]{6}$", b.Slug!);
    }

    [Fact]
    public async Task Other_organiser_cannot_read_update_or_publish()
    {
        var a = await NewUserAsync(); var b = await NewUserAsync();
        var ev = await Catalog.CreateEventAsync(a, Ev());
        Assert.Null(await Catalog.GetOwnEventAsync(b, ev.Id));
        Assert.False(await Catalog.UpdateEventAsync(b, ev.Id, Ev("Hijack")));
        Assert.False(await Catalog.SetPublishedAsync(b, ev.Id, true));
        Assert.Equal(TicketTypeOutcome.NotFound, await Catalog.CreateTicketTypeAsync(b, ev.Id, new TicketTypeForm { Name = "x", Capacity = 1 }));
        Assert.Equal("Fest", (await Catalog.GetOwnEventAsync(a, ev.Id))!.Name);
        Assert.False((await Catalog.GetOwnEventAsync(a, ev.Id))!.IsPublished);
        Assert.Empty(await Catalog.ListOwnEventsAsync(b));
    }

    [Fact]
    public async Task Capacity_cannot_drop_below_sold_but_can_equal_it()
    {
        var org = await NewUserAsync();
        var ev = await Catalog.CreateEventAsync(org, Ev());
        await Catalog.CreateTicketTypeAsync(org, ev.Id, new TicketTypeForm { Name = "GA", Price = 5, Capacity = 10 });
        await Catalog.SetPublishedAsync(org, ev.Id, true); // stage 2C (#3): only published events can be reserved
        var typeId = (await Catalog.GetOwnEventAsync(org, ev.Id))!.TicketTypes[0].Id;
        Assert.Equal(ReserveStatus.Ok, (await _fx.Service.ReserveAndIssueAsync(typeId, 6)).Status);

        var f = new TicketTypeForm { Name = "GA", Price = 5, Capacity = 5 };
        Assert.Equal(TicketTypeOutcome.CapacityBelowSold, await Catalog.UpdateTicketTypeAsync(org, ev.Id, typeId, f));
        Assert.Equal(10, (await Catalog.GetOwnTicketTypeAsync(org, ev.Id, typeId))!.Capacity);
        f.Capacity = 6;
        Assert.Equal(TicketTypeOutcome.Ok, await Catalog.UpdateTicketTypeAsync(org, ev.Id, typeId, f));
        Assert.Equal(6, (await Catalog.GetOwnTicketTypeAsync(org, ev.Id, typeId))!.Capacity);
    }

    [Fact]
    public async Task Sales_end_may_not_be_after_event_end()
    {
        var org = await NewUserAsync();
        var ev = await Catalog.CreateEventAsync(org, Ev());
        var late = ev.EndsAtUtc.AddMinutes(1);
        var o = await Catalog.CreateTicketTypeAsync(org, ev.Id, new TicketTypeForm { Name = "GA", Price = 1, Capacity = 5, SalesEndLocal = late });
        Assert.Equal(TicketTypeOutcome.SalesEndAfterEvent, o);
    }

    [Fact]
    public async Task Reservation_respects_sales_window()
    {
        var org = await NewUserAsync();
        var ev = await Catalog.CreateEventAsync(org, Ev());
        var opens = DbFixture.T0.UtcDateTime.AddHours(1);
        await Catalog.CreateTicketTypeAsync(org, ev.Id, new TicketTypeForm { Name = "Later", Price = 1, Capacity = 5, SalesStartLocal = opens, SalesEndLocal = opens.AddHours(1) });
        await Catalog.SetPublishedAsync(org, ev.Id, true); // stage 2C (#3)
        var typeId = (await Catalog.GetOwnEventAsync(org, ev.Id))!.TicketTypes[0].Id;
        var svc = new TicketingService(_fx.Factory, _fx.Time);
        _fx.Time.Set(DbFixture.T0);
        Assert.Equal(ReserveStatus.NotOnSale, (await svc.ReserveAndIssueAsync(typeId, 1)).Status);
        _fx.Time.Set(DbFixture.T0.AddHours(1));
        Assert.Equal(ReserveStatus.Ok, (await svc.ReserveAndIssueAsync(typeId, 1)).Status);
        _fx.Time.Set(DbFixture.T0.AddHours(2));
        Assert.Equal(ReserveStatus.NotOnSale, (await svc.ReserveAndIssueAsync(typeId, 1)).Status);
        _fx.Time.Set(DbFixture.T0);
    }

    [Fact]
    public async Task Door_staff_may_scan_only_their_organisers_events()
    {
        var orgA = await NewUserAsync(); var orgB = await NewUserAsync();
        var staffA = await NewUserAsync(orgA);
        var evA = await Catalog.CreateEventAsync(orgA, Ev("A"));
        var evB = await Catalog.CreateEventAsync(orgB, Ev("B"));
        Assert.True(await Catalog.DoorStaffMayScanAsync(staffA, evA.Id));
        Assert.False(await Catalog.DoorStaffMayScanAsync(staffA, evB.Id));
        Assert.False(await Catalog.DoorStaffMayScanAsync(orgA, evA.Id)); // not a door-staff account (no organiser link)
        Assert.False(await Catalog.DoorStaffMayScanAsync("", evA.Id));
    }

    [Fact]
    public async Task Public_search_lists_only_published_future_events_and_escapes_wildcards()
    {
        var org = await NewUserAsync();
        var pub = await Catalog.CreateEventAsync(org, Ev("Zebra Gala 100%"));
        await Catalog.SetPublishedAsync(org, pub.Id, true);
        await Catalog.CreateEventAsync(org, Ev("Zebra Draft"));                      // unpublished
        var past = await Catalog.CreateEventAsync(org, new EventForm { Name = "Zebra Past", TimeZoneId = "UTC",
            StartLocal = DbFixture.T0.UtcDateTime.AddDays(-5), EndLocal = DbFixture.T0.UtcDateTime.AddDays(-4) });
        await Catalog.SetPublishedAsync(org, past.Id, true);                          // ended
        var names = (await Catalog.SearchPublicAsync("zebra")).Select(e => e.Name).ToList();
        Assert.Equal(new[] { "Zebra Gala 100%" }, names);
        Assert.Single(await Catalog.SearchPublicAsync("100%"));
        Assert.Empty(await Catalog.SearchPublicAsync("%%%"));   // a literal percent search, not a match-all wildcard
    }
}
