namespace EventPass.Core.Services;

public enum CheckInResult { Ok, AlreadyUsed, WrongEvent, Refunded, Invalid, EventEnded, NotStarted }
public enum RefundResult { Refunded, AlreadyRefunded, AlreadyCheckedIn, NotFound, TooLate }
public enum ReserveStatus { Ok, SoldOut, InvalidQuantity, UnknownTicketType, NotOnSale, NotAvailable }

public sealed record ReserveOutcome(ReserveStatus Status, int OrderId, IReadOnlyList<string> PublicIds)
{
    public static ReserveOutcome Fail(ReserveStatus s) => new(s, 0, Array.Empty<string>());
}

public enum CheckoutStatus { Ok, Invalid, SoldOut, NotOnSale, NotAvailable }

/// <param name="Created">false when the idempotency key had been used before (same order returned, nothing new issued).</param>
public sealed record CheckoutOutcome(CheckoutStatus Status, bool Created, string? Message)
{
    public static CheckoutOutcome Fail(CheckoutStatus s, string m) => new(s, false, m);
}

/// <summary>Who is refunding: an attendee (own tickets, before event start) or an organiser (any ticket of own event).</summary>
public sealed record RefundActor(string UserId, bool AsOrganiser);
