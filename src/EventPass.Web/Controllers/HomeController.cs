using System.Security.Claims;
using EventPass.Core.Services;
using Microsoft.AspNetCore.Mvc;

namespace EventPass.Web.Controllers;

public class HomeController : Controller
{
    private readonly CatalogService _catalog;
    public HomeController(CatalogService catalog) => _catalog = catalog;

    [HttpGet("/")]
    public async Task<IActionResult> Index(string? q)
    {
        ViewData["q"] = q;
        return View(await _catalog.SearchPublicAsync(q));
    }

    [HttpGet("/events")]
    public IActionResult LegacyEvents() => RedirectToActionPermanent(nameof(Index));

    /// <summary>Re-executed by the exception handler with the ORIGINAL method, so it must answer every method (POST included).</summary>
    [Route("/error"), IgnoreAntiforgeryToken]
    public IActionResult Error() => View();
}

public class EventController : Controller
{
    private readonly CatalogService _catalog;
    public EventController(CatalogService catalog) => _catalog = catalog;

    /// <summary>Custom route with the custom "slug" constraint. Unpublished events: 404 unless the viewer is the owning organiser.</summary>
    [HttpGet("/e/{slug:slug}")]
    public async Task<IActionResult> Detail(string slug)
    {
        var page = await _catalog.GetPublicEventAsync(slug, User.FindFirstValue(ClaimTypes.NameIdentifier));
        if (page is null) return NotFound();
        return View(page);
    }
}
