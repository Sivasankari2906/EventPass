using EventPass.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace EventPass.Core.Services;

/// <summary>
/// All state changes are single atomic UPDATE statements (ExecuteUpdateAsync); no read-then-write.
/// Each call uses its own DbContext from the factory, so the service is safe to call concurrently.
/// </summary>
public class TicketingService
{
    private readonly IDbContextFactory<EventPassDbContext> _factory;
    private readonly TimeProvider _time;

    public TicketingService(IDbContextFactory<EventPassDbContext> factory, TimeProvider time)
    {
        _factory = factory;
        _time = time;
    }

    public const int MaxTicketsPerOrder = 10;
    /// <summary>Check-in opens this long before the event starts.</summary>
    public static readonly TimeSpan CheckInLeadTime = TimeSpan.FromHours(6);

    public async Task<ReserveOutcome> ReserveAndIssueAsync(int ticketTypeId, int quantity, CancellationToken ct = default)
    {
        if (quantity <= 0) return ReserveOutcome.Fail(ReserveStatus.InvalidQuantity);

        await using var db = await _factory.CreateDbContextAsync(ct);
        // First statement in the transaction is a write, so SQLite takes the write lock immediately
        // (no read->write lock upgrade, which is what causes SQLITE_BUSY deadlocks).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var outcome = await ReserveLineAsync(db, ticketTypeId, quantity, null, null, ct);
        if (outcome.Status != ReserveStatus.Ok) { await tx.RollbackAsync(ct); return outcome; }
        await tx.CommitAsync(ct);
        return outcome;
    }

    /// <summary>
    /// One atomic reservation (single UPDATE) plus the Order and Tickets. The caller owns the transaction and
    /// must roll back on any non-Ok status.
    /// </summary>
    private async Task<ReserveOutcome> ReserveLineAsync(EventPassDbContext db, int ticketTypeId, int quantity,
        string? userId, string? key, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var rows = await db.TicketTypes
            .Where(t => t.Id == ticketTypeId && t.Capacity - t.Sold >= quantity
                        // Only published events that have not ended can be bought, decided in the same atomic statement.
                        && t.Event!.IsPublished && t.Event.EndsAtUtc > now
                        && (t.SalesStartUtc == null || t.SalesStartUtc <= now)
                        && (t.SalesEndUtc == null || t.SalesEndUtc > now))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Sold, t => t.Sold + quantity), ct);

        if (rows == 0)
        {
            var info = await db.TicketTypes.AsNoTracking().Where(t => t.Id == ticketTypeId)
                .Select(t => new { t.SalesStartUtc, t.SalesEndUtc, t.Event!.IsPublished, t.Event.EndsAtUtc }).FirstOrDefaultAsync(ct);
            if (info is null) return ReserveOutcome.Fail(ReserveStatus.UnknownTicketType);
            if (!info.IsPublished || info.EndsAtUtc <= now) return ReserveOutcome.Fail(ReserveStatus.NotAvailable);
            var outsideWindow = (info.SalesStartUtc is { } ss && now < ss) || (info.SalesEndUtc is { } se && now >= se);
            return ReserveOutcome.Fail(outsideWindow ? ReserveStatus.NotOnSale : ReserveStatus.SoldOut);
        }

        var tt = await db.TicketTypes.AsNoTracking().Where(t => t.Id == ticketTypeId)
            .Select(t => new { t.EventId, t.Price }).SingleAsync(ct);

        var order = new Order
        {
            TicketTypeId = ticketTypeId, Quantity = quantity, CreatedAtUtc = now,
            UserId = userId, IdempotencyKey = key, Total = tt.Price * quantity,
            PaymentMethod = userId is null ? null : "DEMO", PaidAtUtc = userId is null ? null : now
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync(ct);

        var ids = new List<string>(quantity);
        for (var i = 0; i < quantity; i++)
        {
            var id = PublicIdGenerator.New();
            ids.Add(id);
            db.Tickets.Add(new Ticket
            {
                PublicId = id, OrderId = order.Id, TicketTypeId = ticketTypeId,
                EventId = tt.EventId, Status = TicketStatus.Valid
            });
        }
        await db.SaveChangesAsync(ct); // any failure here rolls the reservation back with the transaction
        return new ReserveOutcome(ReserveStatus.Ok, order.Id, ids);
    }

    /// <summary>
    /// Checkout of one or more ticket types in ONE transaction (all lines or nothing), with a SIMULATED payment
    /// (the orders are marked "DEMO" paid; no money or card data exists). Idempotent per (user, key): a repeat of
    /// the same key returns Created=false and issues nothing.
    /// </summary>
    public async Task<CheckoutOutcome> CheckoutAsync(string userId, Guid key, IReadOnlyList<(int TicketTypeId, int Quantity)> lines, CancellationToken ct = default)
    {
        if (lines.Count == 0 || lines.Any(l => l.Quantity <= 0) || lines.Select(l => l.TicketTypeId).Distinct().Count() != lines.Count
            || lines.Sum(l => (long)l.Quantity) > MaxTicketsPerOrder)
            return CheckoutOutcome.Fail(CheckoutStatus.Invalid, $"Choose between 1 and {MaxTicketsPerOrder} tickets in total.");
        var keyStr = key.ToString("D");

        if (await KeyUsedAsync(userId, keyStr, ct)) return new CheckoutOutcome(CheckoutStatus.Ok, false, null);
        try
        {
            return await TryCheckoutAsync(userId, keyStr, lines, ct);
        }
        catch (DbUpdateException)
        {
            // A concurrent request with the same key may have won the unique index; its order is the result.
            if (await KeyUsedAsync(userId, keyStr, CancellationToken.None)) return new CheckoutOutcome(CheckoutStatus.Ok, false, null);
            throw;
        }
    }

    private async Task<bool> KeyUsedAsync(string userId, string key, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.Orders.AsNoTracking().AnyAsync(o => o.UserId == userId && o.IdempotencyKey == key, ct);
    }

    private async Task<CheckoutOutcome> TryCheckoutAsync(string userId, string key, IReadOnlyList<(int TicketTypeId, int Quantity)> lines, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var l in lines.OrderBy(l => l.TicketTypeId))
        {
            var r = await ReserveLineAsync(db, l.TicketTypeId, l.Quantity, userId, key, ct);
            if (r.Status == ReserveStatus.Ok) continue;
            await tx.RollbackAsync(ct); // earlier lines are undone too
            return r.Status switch
            {
                ReserveStatus.SoldOut => CheckoutOutcome.Fail(CheckoutStatus.SoldOut, "Not enough tickets left. Nothing was bought."),
                ReserveStatus.NotOnSale => CheckoutOutcome.Fail(CheckoutStatus.NotOnSale, "These tickets are not on sale right now. Nothing was bought."),
                ReserveStatus.NotAvailable => CheckoutOutcome.Fail(CheckoutStatus.NotAvailable, "This event is not available for sale. Nothing was bought."),
                _ => CheckoutOutcome.Fail(CheckoutStatus.Invalid, "Unknown ticket type. Nothing was bought.")
            };
        }
        await tx.CommitAsync(ct);
        return new CheckoutOutcome(CheckoutStatus.Ok, true, null);
    }

    /// <summary>Door check-in: enforces the window (opens 6 h before start, closes at event end), then the atomic scan.</summary>
    public async Task<CheckInResult> CheckInInWindowAsync(string? publicId, int gateEventId, CancellationToken ct = default)
    {
        await using (var db = await _factory.CreateDbContextAsync(ct))
        {
            var ev = await db.Events.AsNoTracking().Where(e => e.Id == gateEventId)
                .Select(e => new { e.StartsAtUtc, e.EndsAtUtc }).FirstOrDefaultAsync(ct);
            if (ev is null) return CheckInResult.Invalid;
            var now = _time.GetUtcNow().UtcDateTime;
            if (now < ev.StartsAtUtc - CheckInLeadTime) return CheckInResult.NotStarted;
            if (now >= ev.EndsAtUtc) return CheckInResult.EventEnded;
        }
        return await CheckInAsync(publicId, gateEventId, ct);
    }

    /// <summary>
    /// Refund by an attendee (own Valid ticket, event not started) or an organiser (any Valid ticket of own event).
    /// A ticket that is not the actor's is reported as NotFound (no information leak).
    /// </summary>
    public async Task<RefundResult> RefundAsync(string? publicId, RefundActor actor, CancellationToken ct = default)
    {
        if (!PublicIdGenerator.IsWellFormed(publicId)) return RefundResult.NotFound;
        var now = _time.GetUtcNow().UtcDateTime;

        await using var db = await _factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var q = db.Tickets.Where(t => t.PublicId == publicId && t.Status == TicketStatus.Valid && t.CheckedInAt == null);
        q = actor.AsOrganiser
            ? q.Where(t => t.Event!.OrganiserId == actor.UserId)
            : q.Where(t => t.Order!.UserId == actor.UserId && t.Event!.StartsAtUtc > now);
        var rows = await q.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, TicketStatus.Refunded), ct);

        if (rows == 1)
        {
            var typeId = await db.Tickets.AsNoTracking().Where(t => t.PublicId == publicId)
                .Select(t => t.TicketTypeId).SingleAsync(ct);
            await db.TicketTypes.Where(t => t.Id == typeId && t.Sold > 0)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Sold, t => t.Sold - 1), ct);
            await tx.CommitAsync(ct);
            return RefundResult.Refunded;
        }

        var info = await db.Tickets.AsNoTracking().Where(t => t.PublicId == publicId)
            .Select(t => new { t.Status, Buyer = t.Order!.UserId, Org = t.Event!.OrganiserId, t.Event.StartsAtUtc }).FirstOrDefaultAsync(ct);
        await tx.RollbackAsync(ct);
        var mine = info is not null && (actor.AsOrganiser ? info.Org == actor.UserId : info.Buyer == actor.UserId);
        if (!mine) return RefundResult.NotFound;
        return info!.Status switch
        {
            TicketStatus.Refunded => RefundResult.AlreadyRefunded,
            TicketStatus.CheckedIn => RefundResult.AlreadyCheckedIn,
            _ => RefundResult.TooLate // Valid and mine, so the only failing condition left is the event start
        };
    }

    public async Task<CheckInResult> CheckInAsync(string? publicId, int gateEventId, CancellationToken ct = default)
    {
        if (!PublicIdGenerator.IsWellFormed(publicId)) return CheckInResult.Invalid;

        await using var db = await _factory.CreateDbContextAsync(ct);
        var now = _time.GetUtcNow().UtcDateTime;

        var rows = await db.Tickets
            .Where(t => t.PublicId == publicId && t.EventId == gateEventId
                        && t.Status == TicketStatus.Valid && t.CheckedInAt == null
                        && t.Event!.EndsAtUtc > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, TicketStatus.CheckedIn)
                .SetProperty(t => t.CheckedInAt, (DateTime?)now), ct);
        if (rows == 1) return CheckInResult.Ok;

        // Classification only; the decision above was already made atomically.
        var t = await db.Tickets.AsNoTracking().Where(x => x.PublicId == publicId)
            .Select(x => new { x.Status, x.EventId, EndsAt = x.Event!.EndsAtUtc }).FirstOrDefaultAsync(ct);
        if (t is null) return CheckInResult.Invalid;
        if (t.Status == TicketStatus.Refunded) return CheckInResult.Refunded;
        if (t.Status == TicketStatus.CheckedIn) return CheckInResult.AlreadyUsed;
        if (t.EventId != gateEventId) return CheckInResult.WrongEvent;
        if (t.EndsAt <= now) return CheckInResult.EventEnded;
        return CheckInResult.AlreadyUsed; // Valid but lost a race to a concurrent scan
    }

    public async Task<RefundResult> RefundAsync(string? publicId, CancellationToken ct = default)
    {
        if (!PublicIdGenerator.IsWellFormed(publicId)) return RefundResult.NotFound;

        await using var db = await _factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var rows = await db.Tickets
            .Where(t => t.PublicId == publicId && t.Status == TicketStatus.Valid && t.CheckedInAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, TicketStatus.Refunded), ct);

        if (rows == 1)
        {
            var typeId = await db.Tickets.AsNoTracking().Where(t => t.PublicId == publicId)
                .Select(t => t.TicketTypeId).SingleAsync(ct);
            await db.TicketTypes.Where(t => t.Id == typeId && t.Sold > 0)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Sold, t => t.Sold - 1), ct);
            await tx.CommitAsync(ct);
            return RefundResult.Refunded;
        }

        var status = await db.Tickets.AsNoTracking().Where(t => t.PublicId == publicId)
            .Select(t => (TicketStatus?)t.Status).FirstOrDefaultAsync(ct);
        await tx.RollbackAsync(ct);
        return status switch
        {
            null => RefundResult.NotFound,
            TicketStatus.Refunded => RefundResult.AlreadyRefunded,
            _ => RefundResult.AlreadyCheckedIn
        };
    }
}
