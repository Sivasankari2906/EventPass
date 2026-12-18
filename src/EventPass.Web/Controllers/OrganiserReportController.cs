using System.Security.Claims;
using System.Text;
using EventPass.Core.Entities;
using EventPass.Core.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EventPass.Web.Controllers;

[Authorize(Roles = Roles.Organiser)]
public class OrganiserReportController : Controller
{
    private readonly OrderQueryService _orders;
    public OrganiserReportController(OrderQueryService orders) => _orders = orders;
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpGet("/organiser/events/{id:int}/report")]
    public async Task<IActionResult> Index(int id)
    {
        var r = await _orders.GetReportAsync(UserId, id);
        return r is null ? NotFound() : View(r);
    }

    [HttpGet("/organiser/events/{id:int}/report.csv")]
    public async Task<IActionResult> Csv(int id)
    {
        var r = await _orders.GetReportAsync(UserId, id);
        if (r is null) return NotFound();
        Response.Headers.CacheControl = "private, no-store";
        return File(Encoding.UTF8.GetBytes(OrderQueryService.ToCsv(r)), "text/csv; charset=utf-8", $"attendees-event-{id}.csv");
    }
}
