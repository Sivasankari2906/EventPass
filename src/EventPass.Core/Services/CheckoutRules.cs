using System.Globalization;

namespace EventPass.Core.Services;

public sealed record CheckoutLine(int TicketTypeId, string Name, int Quantity, decimal UnitPrice, decimal LineTotal);

public sealed record CheckoutQuote(IReadOnlyList<CheckoutLine> Lines, int Count, decimal Total, IReadOnlyList<string> Errors)
{
    public bool IsValid => Errors.Count == 0 && Count > 0;
    public string TotalText => Total.ToString("0.00", CultureInfo.InvariantCulture);
}

/// <summary>Pure validation + pricing shared by the live-total JSON endpoint and the real checkout.</summary>
public static class CheckoutRules
{
    public static CheckoutQuote Quote(PublicEventPage page, IReadOnlyDictionary<int, int> qty, DateTime nowUtc)
    {
        var errors = new List<string>();
        var lines = new List<CheckoutLine>();
        long count = 0;
        if (page.Event.EndsAtUtc <= nowUtc) errors.Add("This event has already ended.");

        foreach (var (id, q) in qty.OrderBy(k => k.Key))
        {
            var t = page.TicketTypes.FirstOrDefault(x => x.Id == id);
            if (t is null) { errors.Add("Unknown ticket type."); continue; }
            if (q < 0) { errors.Add($"{t.Name}: quantity must not be negative."); continue; }
            if (q == 0) continue;
            count += q;
            switch (t.State)
            {
                case SaleState.NotYetOnSale: errors.Add($"{t.Name}: sales have not started yet."); continue;
                case SaleState.SaleEnded: errors.Add($"{t.Name}: sales have ended."); continue;
                case SaleState.SoldOut: errors.Add($"{t.Name}: sold out."); continue;
            }
            if (q > t.Remaining) { errors.Add($"{t.Name}: only {t.Remaining} left."); continue; }
            lines.Add(new CheckoutLine(t.Id, t.Name, q, t.Price, t.Price * q));
        }
        if (count > TicketingService.MaxTicketsPerOrder)
            errors.Add($"You can buy at most {TicketingService.MaxTicketsPerOrder} tickets per order.");
        var safeCount = (int)Math.Min(count, int.MaxValue);
        return new CheckoutQuote(lines, safeCount, lines.Sum(l => l.LineTotal), errors);
    }
}
