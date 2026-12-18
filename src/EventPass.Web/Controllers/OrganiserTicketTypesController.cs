using System.Security.Claims;
using EventPass.Core.Entities;
using EventPass.Core.Models;
using EventPass.Core.Services;
using EventPass.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EventPass.Web.Controllers;

[Authorize(Roles = Roles.Organiser)]
[ServiceFilter(typeof(OrganiserAuditFilter))]
[Route("organiser/events/{eventId:int}/tickets")]
public class OrganiserTicketTypesController : Controller
{
    private readonly CatalogService _catalog;
    private readonly TimeProvider _time;
    public OrganiserTicketTypesController(CatalogService catalog, TimeProvider time) { _catalog = catalog; _time = time; }
    private string Me => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpGet("")]
    public async Task<IActionResult> Index(int eventId)
    {
        var ev = await _catalog.GetOwnEventAsync(Me, eventId);
        if (ev is null) return NotFound();
        ViewData["TicketForm"] = new TicketTypeForm { Capacity = 100 };
        return View(ev);
    }

    [HttpPost("")]
    public async Task<IActionResult> Create(int eventId, TicketTypeForm form)
    {
        var ev = await _catalog.GetOwnEventAsync(Me, eventId);
        if (ev is null) return NotFound();
        if (ev.EndsAtUtc <= _time.GetUtcNow().UtcDateTime)
            ModelState.AddModelError("", "This event has already ended; ticket types cannot be added.");
        if (ModelState.IsValid)
        {
            var outcome = await _catalog.CreateTicketTypeAsync(Me, eventId, form);
            if (outcome == TicketTypeOutcome.Ok) return RedirectToAction(nameof(Index), new { eventId });
            AddOutcomeError(outcome);
        }
        ViewData["TicketForm"] = form;
        return View(nameof(Index), ev);
    }

    [HttpGet("{id:int}/edit")]
    public async Task<IActionResult> Edit(int eventId, int id)
    {
        var ev = await _catalog.GetOwnEventAsync(Me, eventId);
        var t = await _catalog.GetOwnTicketTypeAsync(Me, eventId, id);
        if (ev is null || t is null) return NotFound();
        ViewData["Event"] = ev; ViewData["TicketTypeId"] = id; ViewData["Sold"] = t.Sold;
        return View(new TicketTypeForm
        {
            Name = t.Name, Price = t.Price, Capacity = t.Capacity,
            SalesStartLocal = t.SalesStartUtc is { } s ? TimeZones.UtcToLocal(s, ev.TimeZoneId) : null,
            SalesEndLocal = t.SalesEndUtc is { } e ? TimeZones.UtcToLocal(e, ev.TimeZoneId) : null
        });
    }

    [HttpPost("{id:int}/edit")]
    public async Task<IActionResult> Edit(int eventId, int id, TicketTypeForm form)
    {
        var ev = await _catalog.GetOwnEventAsync(Me, eventId);
        var t = await _catalog.GetOwnTicketTypeAsync(Me, eventId, id);
        if (ev is null || t is null) return NotFound();
        if (ModelState.IsValid)
        {
            var outcome = await _catalog.UpdateTicketTypeAsync(Me, eventId, id, form);
            if (outcome == TicketTypeOutcome.Ok) return RedirectToAction(nameof(Index), new { eventId });
            if (outcome == TicketTypeOutcome.NotFound) return NotFound();
            AddOutcomeError(outcome);
        }
        ViewData["Event"] = ev; ViewData["TicketTypeId"] = id; ViewData["Sold"] = t.Sold;
        return View(form);
    }

    private void AddOutcomeError(TicketTypeOutcome o)
    {
        var (key, msg) = o switch
        {
            TicketTypeOutcome.CapacityBelowSold => (nameof(TicketTypeForm.Capacity), "Capacity cannot be lower than the number of tickets already sold."),
            TicketTypeOutcome.SalesEndAfterEvent => (nameof(TicketTypeForm.SalesEndLocal), "Sales must end no later than the event ends."),
            _ => ("", "Invalid sale window.")
        };
        ModelState.AddModelError(key, msg);
    }
}
