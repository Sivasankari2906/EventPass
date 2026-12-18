using System.Security.Cryptography;
using EventPass.Core.Entities;
using EventPass.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace EventPass.Core.Services;

public enum TicketTypeOutcome { Ok, NotFound, CapacityBelowSold, SalesEndAfterEvent, InvalidTime }
public enum EventUpdateOutcome { Ok, NotFound, SalesEndAfterEvent }

public sealed record PublicTicketType(int Id, string Name, decimal Price, int Capacity, int Remaining, SaleState State, DateTime? SalesStartUtc, DateTime? SalesEndUtc);
public sealed record PublicEventPage(Event Event, IReadOnlyList<PublicTicketType> TicketTypes, bool ViewerIsOwner);

/// <summary>
/// Organiser-scoped catalogue operations. Every organiser method takes the organiser's id and puts it in the
/// WHERE clause, so a row owned by someone else is indistinguishable from a row that does not exist.
/// </summary>
public class CatalogService
{
    private readonly IDbContextFactory<EventPassDbContext> _factory;
    private readonly TimeProvider _time;

    public CatalogService(IDbContextFactory<EventPassDbContext> factory, TimeProvider time)
    {
        _factory = factory;
        _time = time;
    }

    // ---------- organiser: events ----------

    public async Task<List<Event>> ListOwnEventsAsync(string organiserId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(organiserId)) return new();
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Events.AsNoTracking().Include(e => e.TicketTypes)
            .Where(e => e.OrganiserId == organiserId).OrderBy(e => e.StartsAtUtc).ToListAsync(ct);
    }

    public async Task<Event?> GetOwnEventAsync(string organiserId, int eventId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(organiserId)) return null;
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Events.AsNoTracking().Include(e => e.TicketTypes.OrderBy(t => t.Id))
            .FirstOrDefaultAsync(e => e.Id == eventId && e.OrganiserId == organiserId, ct);
    }

    /// <summary>Form must already be valid (<see cref="EventForm.Validate"/>).</summary>
    public async Task<Event> CreateEventAsync(string organiserId, EventForm f, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(organiserId)) throw new ArgumentException("Organiser required", nameof(organiserId));
        var start = f.StartUtc() ?? throw new ArgumentException("Invalid start", nameof(f));
        var end = f.EndUtc() ?? throw new ArgumentException("Invalid end", nameof(f));
        var baseSlug = DomainRules.Slugify(f.Name);

        for (var attempt = 0; ; attempt++)
        {
            await using var db = await _factory.CreateDbContextAsync(ct);
            // Always a random suffix: a bare name would reveal (by its absence) that another organiser, possibly with an
            // unpublished event, already uses the name.
            var slug = $"{baseSlug}-{RandomSuffix()}";
            if (await db.Events.AnyAsync(e => e.Slug == slug, ct)) continue;
            var ev = new Event
            {
                Slug = slug, Name = f.Name.Trim(), Venue = f.Venue.Trim(), Description = f.Description.Trim(),
                StartsAtUtc = start, EndsAtUtc = end, TimeZoneId = f.TimeZoneId, OrganiserId = organiserId, IsPublished = false
            };
            db.Events.Add(ev);
            try { await db.SaveChangesAsync(ct); return ev; }
            catch (DbUpdateException) when (attempt < 8) { /* unique slug race: retry with a random suffix */ }
        }
    }

    public async Task<bool> UpdateEventAsync(string organiserId, int eventId, EventForm f, CancellationToken ct = default) =>
        await UpdateEventWithOutcomeAsync(organiserId, eventId, f, ct) == EventUpdateOutcome.Ok;

    /// <summary>
    /// The rule "no ticket type may sell past the event's end" is part of the UPDATE's WHERE clause, so a concurrent
    /// ticket-type change cannot slip between a check and the write.
    /// </summary>
    public async Task<EventUpdateOutcome> UpdateEventWithOutcomeAsync(string organiserId, int eventId, EventForm f, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(organiserId)) return EventUpdateOutcome.NotFound;
        var start = f.StartUtc() ?? throw new ArgumentException("Invalid start", nameof(f));
        var end = f.EndUtc() ?? throw new ArgumentException("Invalid end", nameof(f));
        await using var db = await _factory.CreateDbContextAsync(ct);
        var rows = await db.Events
            .Where(e => e.Id == eventId && e.OrganiserId == organiserId
                        && !e.TicketTypes.Any(t => t.SalesEndUtc != null && t.SalesEndUtc > end))
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Name, f.Name.Trim()).SetProperty(e => e.Venue, f.Venue.Trim())
                .SetProperty(e => e.Description, f.Description.Trim()).SetProperty(e => e.StartsAtUtc, start)
                .SetProperty(e => e.EndsAtUtc, end).SetProperty(e => e.TimeZoneId, f.TimeZoneId), ct);
        if (rows == 1) return EventUpdateOutcome.Ok;
        var owned = await db.Events.AsNoTracking().AnyAsync(e => e.Id == eventId && e.OrganiserId == organiserId, ct);
        return owned ? EventUpdateOutcome.SalesEndAfterEvent : EventUpdateOutcome.NotFound;
    }

    public async Task<bool> SetPublishedAsync(string organiserId, int eventId, bool published, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(organiserId)) return false;
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Events.Where(e => e.Id == eventId && e.OrganiserId == organiserId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsPublished, published), ct) == 1;
    }

    // ---------- organiser: ticket types ----------

    public async Task<TicketTypeOutcome> CreateTicketTypeAsync(string organiserId, int eventId, TicketTypeForm f, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(organiserId)) return TicketTypeOutcome.NotFound;
        await using var db = await _factory.CreateDbContextAsync(ct);
        var ev = await db.Events.AsNoTracking().Where(e => e.Id == eventId && e.OrganiserId == organiserId)
            .Select(e => new { e.TimeZoneId, e.EndsAtUtc }).FirstOrDefaultAsync(ct);
        if (ev is null) return TicketTypeOutcome.NotFound;
        var (ok, s, e2) = ConvertWindow(f, ev.TimeZoneId);
        if (!ok) return TicketTypeOutcome.InvalidTime;
        if (e2 is { } we && we > ev.EndsAtUtc) return TicketTypeOutcome.SalesEndAfterEvent;
        db.TicketTypes.Add(new TicketType
        {
            EventId = eventId, Name = f.Name.Trim(), Price = f.Price, Capacity = f.Capacity, SalesStartUtc = s, SalesEndUtc = e2
        });
        await db.SaveChangesAsync(ct);
        return TicketTypeOutcome.Ok;
    }

    /// <summary>The capacity floor is enforced inside the UPDATE (Sold &lt;= new capacity), so a concurrent sale cannot slip below it.</summary>
    public async Task<TicketTypeOutcome> UpdateTicketTypeAsync(string organiserId, int eventId, int ticketTypeId, TicketTypeForm f, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(organiserId)) return TicketTypeOutcome.NotFound;
        await using var db = await _factory.CreateDbContextAsync(ct);
        var ev = await db.Events.AsNoTracking().Where(e => e.Id == eventId && e.OrganiserId == organiserId)
            .Select(e => new { e.TimeZoneId, e.EndsAtUtc }).FirstOrDefaultAsync(ct);
        if (ev is null) return TicketTypeOutcome.NotFound;
        var (ok, s, e2) = ConvertWindow(f, ev.TimeZoneId);
        if (!ok) return TicketTypeOutcome.InvalidTime;
        if (e2 is { } we && we > ev.EndsAtUtc) return TicketTypeOutcome.SalesEndAfterEvent;

        var name = f.Name.Trim();
        var rows = await db.TicketTypes
            .Where(t => t.Id == ticketTypeId && t.EventId == eventId && t.Event!.OrganiserId == organiserId && t.Sold <= f.Capacity)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Name, name).SetProperty(t => t.Price, f.Price)
                .SetProperty(t => t.Capacity, f.Capacity).SetProperty(t => t.SalesStartUtc, s).SetProperty(t => t.SalesEndUtc, e2), ct);
        if (rows == 1) return TicketTypeOutcome.Ok;

        var exists = await db.TicketTypes.AsNoTracking().AnyAsync(t => t.Id == ticketTypeId && t.EventId == eventId && t.Event!.OrganiserId == organiserId, ct);
        return exists ? TicketTypeOutcome.CapacityBelowSold : TicketTypeOutcome.NotFound;
    }

    public async Task<TicketType?> GetOwnTicketTypeAsync(string organiserId, int eventId, int ticketTypeId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(organiserId)) return null;
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.TicketTypes.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == ticketTypeId && t.EventId == eventId && t.Event!.OrganiserId == organiserId, ct);
    }

    private static (bool Ok, DateTime? Start, DateTime? End) ConvertWindow(TicketTypeForm f, string zone)
    {
        DateTime? s = null, e = null;
        if (f.SalesStartLocal is { } a) { s = TimeZones.LocalToUtc(a, zone); if (s is null) return (false, null, null); }
        if (f.SalesEndLocal is { } b) { e = TimeZones.LocalToUtc(b, zone); if (e is null) return (false, null, null); }
        if (s is { } su && e is { } eu && eu <= su) return (false, null, null);
        return (true, s, e);
    }

    // ---------- door staff scope ----------

    /// <summary>True when the door-staff account was created by the organiser who owns the event.</summary>
    public async Task<bool> DoorStaffMayScanAsync(string doorStaffUserId, int eventId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(doorStaffUserId)) return false;
        await using var db = await _factory.CreateDbContextAsync(ct);
        var orgId = await db.Users.AsNoTracking().Where(u => u.Id == doorStaffUserId).Select(u => u.OrganiserId).FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(orgId)) return false;
        return await db.Events.AsNoTracking().AnyAsync(e => e.Id == eventId && e.OrganiserId == orgId, ct);
    }

    // ---------- public ----------

    public async Task<List<Event>> SearchPublicAsync(string? query, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        await using var db = await _factory.CreateDbContextAsync(ct);
        var q = db.Events.AsNoTracking().Include(e => e.TicketTypes)
            .Where(e => e.IsPublished && e.EndsAtUtc > now && e.Slug != null);
        if (!string.IsNullOrWhiteSpace(query))
        {
            var term = query.Trim();
            if (term.Length > 100) term = term[..100];
            var pattern = "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            q = q.Where(e => EF.Functions.Like(e.Name, pattern, "\\") || EF.Functions.Like(e.Venue, pattern, "\\"));
        }
        return await q.OrderBy(e => e.StartsAtUtc).Take(200).ToListAsync(ct);
    }

    /// <summary>Null (so the caller returns 404) when the slug is unknown, or the event is unpublished and the viewer is not its organiser.</summary>
    public async Task<PublicEventPage?> GetPublicEventAsync(string slug, string? viewerUserId, CancellationToken ct = default)
    {
        if (!DomainRules.IsValidSlug(slug)) return null;
        await using var db = await _factory.CreateDbContextAsync(ct);
        var ev = await db.Events.AsNoTracking().Include(e => e.TicketTypes.OrderBy(t => t.Id)).FirstOrDefaultAsync(e => e.Slug == slug, ct);
        if (ev is null) return null;
        var owner = viewerUserId is not null && ev.OrganiserId == viewerUserId;
        if (!ev.IsPublished && !owner) return null;
        var now = _time.GetUtcNow().UtcDateTime;
        var types = ev.TicketTypes.Select(t => new PublicTicketType(t.Id, t.Name, t.Price, t.Capacity,
            DomainRules.Remaining(t.Capacity, t.Sold), DomainRules.GetSaleState(t, now), t.SalesStartUtc, t.SalesEndUtc)).ToList();
        return new PublicEventPage(ev, types, owner);
    }

    private static string RandomSuffix() => Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
}
