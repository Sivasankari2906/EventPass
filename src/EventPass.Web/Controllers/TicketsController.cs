using System.Security.Claims;
using EventPass.Core.Entities;
using EventPass.Core.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EventPass.Web.Controllers;

public class TicketsController : Controller
{
    private readonly OrderQueryService _orders;
    private readonly TicketingService _tickets;
    public TicketsController(OrderQueryService orders, TicketingService tickets) { _orders = orders; _tickets = tickets; }

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [Authorize(Roles = Roles.Attendee), HttpGet("/my/tickets")]
    public async Task<IActionResult> Mine() => View(await _orders.GetMyOrdersAsync(UserId));

    /// <summary>Login required. Only the ticket owner or the organiser of its event; everyone else (and unknown ids) gets 404.</summary>
    [Authorize, HttpGet("/tickets/{publicId}/qr.png")]
    public async Task<IActionResult> Qr(string publicId)
    {
        if (!await _orders.UserMayViewTicketAsync(publicId, UserId)) return NotFound();
        Response.Headers.CacheControl = "private, no-store";
        return File(QrService.Png(publicId), "image/png");
    }

    [Authorize(Roles = "Attendee,Organiser"), HttpPost("/tickets/{publicId}/refund")]
    public async Task<IActionResult> Refund(string publicId, string? returnUrl)
    {
        var asOrganiser = User.IsInRole(Roles.Organiser);
        var r = await _tickets.RefundAsync(publicId, new RefundActor(UserId, asOrganiser));
        if (r == RefundResult.NotFound) return NotFound();
        TempData["Flash"] = r switch
        {
            RefundResult.Refunded => "Ticket refunded. (Demo: no money was moved.)",
            RefundResult.AlreadyRefunded => "That ticket was already refunded.",
            RefundResult.AlreadyCheckedIn => "A checked-in ticket cannot be refunded.",
            RefundResult.TooLate => "Refunds are closed: the event has started.",
            _ => "Refund not possible."
        };
        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) return LocalRedirect(returnUrl);
        return asOrganiser ? RedirectToAction("Index", "OrganiserEvents") : RedirectToAction(nameof(Mine));
    }
}
