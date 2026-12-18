using System.Security.Claims;
using EventPass.Core.Entities;
using EventPass.Core.Services;
using EventPass.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace EventPass.Web.Controllers;

[Authorize(Roles = "DoorStaff,Organiser")]
public class ScanController : Controller
{
    private readonly OrderQueryService _orders;
    private readonly UserManager<AppUser> _users;
    private readonly JwtSettings _jwt;
    private readonly TimeProvider _time;

    public ScanController(OrderQueryService orders, UserManager<AppUser> users, JwtSettings jwt, TimeProvider time)
    { _orders = orders; _users = users; _jwt = jwt; _time = time; }

    /// <summary>The organiser whose events this account may scan: itself, or (door staff) the linked organiser.</summary>
    private async Task<string?> ScopeAsync()
    {
        var id = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        if (User.IsInRole(Roles.Organiser)) return id;
        return (await _users.FindByIdAsync(id))?.OrganiserId;
    }

    [HttpGet("/scan")]
    public async Task<IActionResult> Index()
    {
        var scope = await ScopeAsync();
        var events = string.IsNullOrEmpty(scope) ? new List<Event>() : await _orders.ScannableEventsAsync(scope);
        return View(events);
    }

    /// <summary>Cookie-authenticated (+ antiforgery) issue of a 10-minute JWT for /api/checkin.</summary>
    [HttpPost("/scan/token")]
    public async Task<IActionResult> Token()
    {
        var me = await _users.FindByIdAsync(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        if (me is null || await _users.IsLockedOutAsync(me)) return StatusCode(403); // disabled account: no new tokens
        var scope = await ScopeAsync();
        if (string.IsNullOrEmpty(scope)) return StatusCode(403);
        var role = User.IsInRole(Roles.Organiser) ? Roles.Organiser : Roles.DoorStaff;
        var token = _jwt.CreateToken(User.FindFirstValue(ClaimTypes.NameIdentifier)!, role, scope, _time.GetUtcNow().UtcDateTime);
        Response.Headers.CacheControl = "no-store";
        return Json(new { token, expiresInSeconds = (int)JwtSettings.Lifetime.TotalSeconds });
    }
}
