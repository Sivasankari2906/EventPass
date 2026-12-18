using EventPass.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace EventPass.Core.Services;

public sealed record TicketView(string PublicId, TicketStatus Status, DateTime? CheckedInAt, bool CanRefund);
public sealed record OrderLineView(string EventName, string? EventSlug, DateTime EventStartsUtc, string EventTimeZone,
    string TicketTypeName, int Quantity, decimal Total, IReadOnlyList<TicketView> Tickets);
public sealed record OrderGroupView(string Key, DateTime CreatedAtUtc, decimal Total, IReadOnlyList<OrderLineView> Lines);

public sealed record ScanInfo(string? TicketTypeName, string? FirstName, int CheckedIn, int Total);

public sealed record AttendeeRow(string PublicId, string FirstName, string TicketTypeName, TicketStatus Status, DateTime? CheckedInAt);
public sealed record EventReport(Event Event, int Capacity, int Sold, int Refunded, int CheckedIn, int Remaining, IReadOnlyList<AttendeeRow> Attendees);

/// <summary>Read-side queries for orders, tickets, door scans and organiser reports. Every query is scoped by the caller's id.</summary>
public class OrderQueryService
{
    public const string GuestName = "Guest";
    private readonly IDbContextFactory<EventPassDbContext> _factory;
    private readonly TimeProvider _time;

    public OrderQueryService(IDbContextFactory<EventPassDbContext> factory, TimeProvider time) { _factory = factory; _time = time; }

    /// <summary>One checkout (all orders sharing the key) of this user, or null (also when the key belongs to someone else).</summary>
    public async Task<OrderGroupView?> GetCheckoutAsync(string userId, string key, CancellationToken ct = default)
    {
        var all = await LoadAsync(userId, key, ct);
        return all.FirstOrDefault();
    }

    public Task<List<OrderGroupView>> GetMyOrdersAsync(string userId, CancellationToken ct = default) => LoadAsync(userId, null, ct);

    private async Task<List<OrderGroupView>> LoadAsync(string userId, string? key, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        await using var db = await _factory.CreateDbContextAsync(ct);
        var q = db.Orders.AsNoTracking().Where(o => o.UserId == userId);
        if (key is not null) q = q.Where(o => o.IdempotencyKey == key);
        var orders = await q.OrderByDescending(o => o.Id).Select(o => new
        {
            o.Id, o.IdempotencyKey, o.CreatedAtUtc, o.Total, o.Quantity,
            TypeName = o.TicketType!.Name, EventName = o.TicketType.Event!.Name, o.TicketType.Event.Slug,
            o.TicketType.Event.StartsAtUtc, o.TicketType.Event.TimeZoneId
        }).Take(500).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var tickets = await db.Tickets.AsNoTracking().Where(t => ids.Contains(t.OrderId)).OrderBy(t => t.Id)
            .Select(t => new { t.OrderId, t.PublicId, t.Status, t.CheckedInAt }).ToListAsync(ct);
        var byOrder = tickets.ToLookup(t => t.OrderId);

        return orders.GroupBy(o => o.IdempotencyKey ?? $"order-{o.Id}").Select(g => new OrderGroupView(
            g.Key, g.Min(o => o.CreatedAtUtc), g.Sum(o => o.Total),
            g.OrderBy(o => o.Id).Select(o => new OrderLineView(o.EventName, o.Slug, o.StartsAtUtc, o.TimeZoneId, o.TypeName, o.Quantity, o.Total,
                byOrder[o.Id].Select(t => new TicketView(t.PublicId, t.Status, t.CheckedInAt,
                    t.Status == TicketStatus.Valid && o.StartsAtUtc > now)).ToList())).ToList())).ToList();
    }

    /// <summary>True when the user bought the ticket or organises its event. Anything else (including unknown ids) is false.</summary>
    public async Task<bool> UserMayViewTicketAsync(string publicId, string userId, CancellationToken ct = default)
    {
        if (!PublicIdGenerator.IsWellFormed(publicId) || string.IsNullOrEmpty(userId)) return false;
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Tickets.AsNoTracking().AnyAsync(t => t.PublicId == publicId
            && (t.Order!.UserId == userId || t.Event!.OrganiserId == userId), ct);
    }

    /// <summary>Gate details for the scan response. Ticket details are only given when the ticket belongs to the gate's event.</summary>
    public async Task<ScanInfo> GetScanInfoAsync(string? publicId, int eventId, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var checkedIn = await db.Tickets.AsNoTracking().CountAsync(t => t.EventId == eventId && t.Status == TicketStatus.CheckedIn, ct);
        var total = await db.Tickets.AsNoTracking().CountAsync(t => t.EventId == eventId && t.Status != TicketStatus.Refunded, ct);
        string? type = null, first = null;
        if (PublicIdGenerator.IsWellFormed(publicId))
        {
            var t = await db.Tickets.AsNoTracking().Where(x => x.PublicId == publicId && x.EventId == eventId)
                .Select(x => new { Type = x.TicketType!.Name, Name = db.Users.Where(u => u.Id == x.Order!.UserId).Select(u => u.FirstName).FirstOrDefault() })
                .FirstOrDefaultAsync(ct);
            if (t is not null) { type = t.Type; first = string.IsNullOrWhiteSpace(t.Name) ? GuestName : t.Name; }
        }
        return new ScanInfo(type, first, checkedIn, total);
    }

    /// <summary>Events the account may scan right now: own events (organiser) or the linked organiser's (door staff), inside the check-in window.</summary>
    public async Task<List<Event>> ScannableEventsAsync(string organiserScopeId, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var from = now + TicketingService.CheckInLeadTime; // start - 6h <= now  <=>  start <= now + 6h
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Events.AsNoTracking()
            .Where(e => e.OrganiserId == organiserScopeId && e.IsPublished && e.StartsAtUtc <= from && e.EndsAtUtc > now)
            .OrderBy(e => e.StartsAtUtc).ToListAsync(ct);
    }

    /// <summary>Null when the event is not owned by this organiser (caller returns 404).</summary>
    public async Task<EventReport?> GetReportAsync(string organiserId, int eventId, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var ev = await db.Events.AsNoTracking().Where(e => e.Id == eventId && e.OrganiserId == organiserId).FirstOrDefaultAsync(ct);
        if (ev is null) return null;
        var types = await db.TicketTypes.AsNoTracking().Where(t => t.EventId == eventId).Select(t => new { t.Capacity, t.Sold }).ToListAsync(ct);
        var rows = await db.Tickets.AsNoTracking().Where(t => t.EventId == eventId).OrderBy(t => t.Id).Select(t => new
        {
            t.PublicId, t.Status, t.CheckedInAt, Type = t.TicketType!.Name,
            Name = db.Users.Where(u => u.Id == t.Order!.UserId).Select(u => u.FirstName).FirstOrDefault()
        }).ToListAsync(ct);
        var attendees = rows.Select(r => new AttendeeRow(r.PublicId, string.IsNullOrWhiteSpace(r.Name) ? GuestName : r.Name!, r.Type, r.Status, r.CheckedInAt)).ToList();
        var capacity = types.Sum(t => t.Capacity);
        var sold = types.Sum(t => t.Sold);
        return new EventReport(ev, capacity, sold, rows.Count(r => r.Status == TicketStatus.Refunded),
            rows.Count(r => r.Status == TicketStatus.CheckedIn), Math.Max(0, capacity - sold), attendees);
    }

    /// <summary>CSV with formula-injection neutralisation (cells starting = + - @ TAB CR get a leading apostrophe) and RFC 4180 quoting.</summary>
    public static string ToCsv(EventReport r)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("Name,Ticket type,Status,Checked in at (UTC)\r\n");
        foreach (var a in r.Attendees)
            sb.Append(string.Join(',', Cell(a.FirstName), Cell(a.TicketTypeName), Cell(a.Status.ToString()),
                Cell(a.CheckedInAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? ""))).Append("\r\n");
        return sb.ToString();
    }

    public static string Cell(string? v)
    {
        v ??= "";
        if (v.Length > 0 && (v[0] is '=' or '+' or '-' or '@' or '\t' or '\r')) v = "'" + v;
        return v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }
}
