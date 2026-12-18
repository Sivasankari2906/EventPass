using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc.Filters;

namespace EventPass.Web.Infrastructure;

/// <summary>
/// Audit log for organiser actions. Logs only: controller, action, HTTP method, numeric route ids, response status
/// and a truncated SHA-256 of the user id. Never logs e-mail addresses, names, form values, query strings or passwords.
/// </summary>
public sealed class OrganiserAuditFilter : IAsyncActionFilter
{
    private readonly ILogger<OrganiserAuditFilter> _log;
    public OrganiserAuditFilter(ILogger<OrganiserAuditFilter> log) => _log = log;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var executed = await next();
        var http = context.HttpContext;
        var rv = context.RouteData.Values;
        // The response status is not final until the result executes, so log the result type (e.g. RedirectToActionResult, NotFoundResult).
        var status = executed.Result?.GetType().Name ?? "none";
        _log.LogInformation("AUDIT organiser-action {Controller}.{Action} {Method} eventId={EventId} id={Id} result={Result} actor={Actor} exception={Failed}",
            rv["controller"], rv["action"], http.Request.Method, NumericOrNull(rv["eventId"]), NumericOrNull(rv["id"]),
            status, ActorHash(http.User), executed.Exception is not null);
    }

    private static string? NumericOrNull(object? v) => v is not null && int.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), out var n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    private static string ActorHash(ClaimsPrincipal user)
    {
        var id = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (id is null) return "anonymous";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..8].ToLowerInvariant();
    }
}
