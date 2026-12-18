using EventPass.Core.Services;

namespace EventPass.Web.Infrastructure;

/// <summary>Custom route constraint {slug:slug}: lower-case ASCII letters, digits and single hyphens, max 100 chars.</summary>
public sealed class SlugRouteConstraint : IRouteConstraint
{
    public bool Match(HttpContext? httpContext, IRouter? route, string routeKey, RouteValueDictionary values, RouteDirection routeDirection)
        => values.TryGetValue(routeKey, out var v) && DomainRules.IsValidSlug(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture));
}
