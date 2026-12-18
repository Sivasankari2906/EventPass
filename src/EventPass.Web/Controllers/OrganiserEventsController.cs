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
[Route("organiser/events")]
public class OrganiserEventsController : Controller
{
    private readonly CatalogService _catalog;
    private readonly TimeProvider _time;
    public OrganiserEventsController(CatalogService catalog, TimeProvider time) { _catalog = catalog; _time = time; }
    private string Me => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpGet("")]
    public async Task<IActionResult> Index() => View(await _catalog.ListOwnEventsAsync(Me));

    [HttpGet("create")]
    public IActionResult Create() { ViewData["Zones"] = TimeZones.Selectable(); return View(new EventForm()); }

    [HttpPost("create")]
    public async Task<IActionResult> Create(EventForm form)
    {
        if (ModelState.IsValid && form.StartUtc() is { } start && start <= _time.GetUtcNow().UtcDateTime)
            ModelState.AddModelError(nameof(form.StartLocal), "The event cannot start in the past.");
        if (!ModelState.IsValid) { ViewData["Zones"] = TimeZones.Selectable(); return View(form); }
        var ev = await _catalog.CreateEventAsync(Me, form);
        return RedirectToAction(nameof(Index), new { created = ev.Id });
    }

    [HttpGet("{id:int}/edit")]
    public async Task<IActionResult> Edit(int id)
    {
        var ev = await _catalog.GetOwnEventAsync(Me, id);
        if (ev is null) return NotFound();
        ViewData["Zones"] = TimeZones.Selectable(); ViewData["EventId"] = id;
        return View(new EventForm
        {
            Name = ev.Name, Venue = ev.Venue, Description = ev.Description, TimeZoneId = ev.TimeZoneId,
            StartLocal = TimeZones.UtcToLocal(ev.StartsAtUtc, ev.TimeZoneId), EndLocal = TimeZones.UtcToLocal(ev.EndsAtUtc, ev.TimeZoneId)
        });
    }

    [HttpPost("{id:int}/edit")]
    public async Task<IActionResult> Edit(int id, EventForm form)
    {
        // Ownership is checked before anything else so another organiser's event id never gets a validation page.
        var current = await _catalog.GetOwnEventAsync(Me, id);
        if (current is null) return NotFound();
        // Moving the start into the past is refused; an unchanged start (editing an already running or ended event's text) is fine.
        if (ModelState.IsValid && form.StartUtc() is { } start && start != current.StartsAtUtc && start <= _time.GetUtcNow().UtcDateTime)
            ModelState.AddModelError(nameof(form.StartLocal), "The event cannot start in the past.");
        if (ModelState.IsValid)
        {
            switch (await _catalog.UpdateEventWithOutcomeAsync(Me, id, form))
            {
                case EventUpdateOutcome.Ok: return RedirectToAction(nameof(Index));
                case EventUpdateOutcome.NotFound: return NotFound();
                default:
                    ModelState.AddModelError(nameof(form.EndLocal),
                        "A ticket type sells tickets until after this end time. Change the ticket sales end first, then shorten the event.");
                    break;
            }
        }
        ViewData["Zones"] = TimeZones.Selectable(); ViewData["EventId"] = id;
        return View(form);
    }

    [HttpPost("{id:int}/publish")]
    public async Task<IActionResult> Publish(int id) => await _catalog.SetPublishedAsync(Me, id, true) ? RedirectToAction(nameof(Index)) : NotFound();

    [HttpPost("{id:int}/unpublish")]
    public async Task<IActionResult> Unpublish(int id) => await _catalog.SetPublishedAsync(Me, id, false) ? RedirectToAction(nameof(Index)) : NotFound();
}
