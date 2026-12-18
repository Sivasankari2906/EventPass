using EventPass.Core;
using EventPass.Core.Entities;
using EventPass.Core.Models;
using EventPass.Core.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace EventPass.Web.Infrastructure;

public static class Roles_
{
    public static async Task EnsureRolesAsync(IServiceProvider sp)
    {
        var rm = sp.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var r in Roles.All)
            if (!await rm.RoleExistsAsync(r)) await rm.CreateAsync(new IdentityRole(r));
    }
}

/// <summary>
/// Development-only demo data. The shared demo password is read from configuration key EventPass:SeedPassword
/// (environment variable EventPass__SeedPassword, or `dotnet user-secrets set EventPass:SeedPassword ...`).
/// If it is not set, nothing is seeded. The password is never logged.
/// </summary>
public static class DevSeed
{
    public const string OrganiserEmail = "organiser@eventpass.test";
    public const string AttendeeEmail = "attendee@eventpass.test";
    public const string DoorStaffEmail = "door@eventpass.test";

    public static async Task RunAsync(IServiceProvider sp, IConfiguration cfg, ILogger log)
    {
        var password = cfg["EventPass:SeedPassword"];
        if (string.IsNullOrWhiteSpace(password))
        {
            log.LogWarning("Dev seed skipped: configuration key EventPass:SeedPassword is not set.");
            return;
        }
        var um = sp.GetRequiredService<UserManager<AppUser>>();
        var organiser = await EnsureUserAsync(um, OrganiserEmail, password, Roles.Organiser, null, log, "Olivia");
        await EnsureUserAsync(um, AttendeeEmail, password, Roles.Attendee, null, log, "Alex");
        if (organiser is null) return;
        await EnsureUserAsync(um, DoorStaffEmail, password, Roles.DoorStaff, organiser.Id, log, "Dana");

        var catalog = sp.GetRequiredService<CatalogService>();
        if ((await catalog.ListOwnEventsAsync(organiser.Id)).Count > 0) return;
        var now = DateTime.UtcNow;
        var d1 = now.Date.AddDays(30).AddHours(19);
        var live = await catalog.CreateEventAsync(organiser.Id, new EventForm
        {
            Name = "Demo Concert", Venue = "Town Hall", Description = "A demo concert.",
            StartLocal = d1, EndLocal = d1.AddHours(3), TimeZoneId = "UTC"
        });
        await catalog.CreateTicketTypeAsync(organiser.Id, live.Id, new TicketTypeForm { Name = "General", Price = 20m, Capacity = 100 });
        await catalog.CreateTicketTypeAsync(organiser.Id, live.Id, new TicketTypeForm { Name = "VIP", Price = 75m, Capacity = 5 });
        await catalog.SetPublishedAsync(organiser.Id, live.Id, true);
        var d2 = now.Date.AddDays(60).AddHours(10);
        var draft = await catalog.CreateEventAsync(organiser.Id, new EventForm
        {
            Name = "Draft Workshop", Venue = "Library", Description = "Unpublished draft.",
            StartLocal = d2, EndLocal = d2.AddHours(4), TimeZoneId = "Europe/London"
        });
        await catalog.CreateTicketTypeAsync(organiser.Id, draft.Id, new TicketTypeForm { Name = "Seat", Price = 0m, Capacity = 30 });
        log.LogInformation("Dev seed created demo users and 2 events.");
    }

    private static async Task<AppUser?> EnsureUserAsync(UserManager<AppUser> um, string email, string password, string role, string? organiserId, ILogger log, string firstName)
    {
        var existing = await um.FindByEmailAsync(email);
        if (existing is not null) return existing;
        var u = new AppUser { UserName = email, Email = email, EmailConfirmed = true, OrganiserId = organiserId, FirstName = firstName };
        var r = await um.CreateAsync(u, password);
        if (!r.Succeeded)
        {
            log.LogWarning("Dev seed: could not create {Role} demo user: {Codes}", role, string.Join(",", r.Errors.Select(e => e.Code)));
            return null;
        }
        await um.AddToRoleAsync(u, role);
        return u;
    }
}
