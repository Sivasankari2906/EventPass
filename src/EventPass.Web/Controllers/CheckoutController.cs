using System.Security.Claims;
using EventPass.Core.Entities;
using EventPass.Core.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EventPass.Web.Controllers;

public class CheckoutController : Controller
{
    private readonly CatalogService _catalog;
    private readonly TicketingService _tickets;
    private readonly OrderQueryService _orders;
    private readonly TimeProvider _time;

    public CheckoutController(CatalogService catalog, TicketingService tickets, OrderQueryService orders, TimeProvider time)
    { _catalog = catalog; _tickets = tickets; _orders = orders; _time = time; }

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    /// <summary>Live total for the event page (public, read-only, nothing is reserved). Query: qty[ticketTypeId]=n.</summary>
    [HttpGet("/e/{slug:slug}/quote")]
    public async Task<IActionResult> Quote(string slug, Dictionary<int, int>? qty)
    {
        var page = await _catalog.GetPublicEventAsync(slug, User.FindFirstValue(ClaimTypes.NameIdentifier));
        if (page is null) return NotFound();
        if (!ModelState.IsValid) return Json(new { total = "0.00", count = 0, lines = Array.Empty<object>(), errors = new[] { "Invalid quantity." } });
        var q = CheckoutRules.Quote(page, qty ?? new(), _time.GetUtcNow().UtcDateTime);
        Response.Headers.CacheControl = "no-store";
        return Json(new
        {
            total = q.TotalText, count = q.Count, errors = q.Errors,
            lines = q.Lines.Select(l => new { ticketTypeId = l.TicketTypeId, name = l.Name, quantity = l.Quantity,
                unitPrice = l.UnitPrice.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                lineTotal = l.LineTotal.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) })
        });
    }

    /// <summary>Works as a normal form post (no JavaScript needed). The hidden "key" GUID makes a resubmit return the same order.</summary>
    [Authorize(Roles = Roles.Attendee), HttpPost("/e/{slug:slug}/checkout")]
    public async Task<IActionResult> Checkout(string slug, Guid key, Dictionary<int, int>? qty)
    {
        var page = await _catalog.GetPublicEventAsync(slug, UserId);
        if (page is null) return NotFound();

        string? Fail(IEnumerable<string> errors) { ViewData["CheckoutErrors"] = errors.ToList(); return null; }
        IActionResult Redisplay(int status, IEnumerable<string> errors)
        {
            Fail(errors);
            ViewData["Qty"] = qty ?? new Dictionary<int, int>();
            ViewData["Key"] = key == Guid.Empty ? Guid.NewGuid() : key;
            Response.StatusCode = status;
            return View("~/Views/Event/Detail.cshtml", page);
        }

        if (!ModelState.IsValid) return Redisplay(400, new[] { "Quantities must be whole numbers." });
        if (key == Guid.Empty) return Redisplay(400, new[] { "Missing checkout key. Reload the page and try again." });

        // A repeat of an already-used key returns the existing order even if capacity has since changed.
        var existing = await _orders.GetCheckoutAsync(UserId, key.ToString("D"));
        if (existing is not null) return RedirectToAction(nameof(Confirmation), new { key });

        var quote = CheckoutRules.Quote(page, qty ?? new(), _time.GetUtcNow().UtcDateTime);
        if (quote.Errors.Count > 0) return Redisplay(400, quote.Errors);
        if (quote.Count == 0) return Redisplay(400, new[] { "Choose at least one ticket." });

        var outcome = await _tickets.CheckoutAsync(UserId, key, quote.Lines.Select(l => (l.TicketTypeId, l.Quantity)).ToList());
        return outcome.Status switch
        {
            CheckoutStatus.Ok => RedirectToAction(nameof(Confirmation), new { key }),
            CheckoutStatus.SoldOut or CheckoutStatus.NotOnSale or CheckoutStatus.NotAvailable => Redisplay(409, new[] { outcome.Message ?? "Sold out." }),
            _ => Redisplay(400, new[] { outcome.Message ?? "Invalid order." })
        };
    }

    [Authorize(Roles = Roles.Attendee), HttpGet("/orders/{key:guid}")]
    public async Task<IActionResult> Confirmation(Guid key)
    {
        var order = await _orders.GetCheckoutAsync(UserId, key.ToString("D"));
        if (order is null) return NotFound();
        return View(order);
    }
}
