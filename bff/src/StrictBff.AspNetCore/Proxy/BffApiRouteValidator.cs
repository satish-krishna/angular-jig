using StrictBff.AspNetCore.Configuration;

namespace StrictBff.AspNetCore.Proxy;

/// <summary>
/// Startup validation for <c>Bff:ApiRoutes</c>. The BFF forwards only endpoints that are listed
/// one by one, so an empty list, a catch-all path or a route without methods is a configuration
/// error rather than something to fill in with a default.
/// </summary>
public static class BffApiRouteValidator
{
    private static readonly HashSet<string> SupportedMethods = new(StringComparer.Ordinal)
    {
        HttpMethods.Get,
        HttpMethods.Head,
        HttpMethods.Post,
        HttpMethods.Put,
        HttpMethods.Patch,
        HttpMethods.Delete,
    };

    public static void Validate(IReadOnlyList<BffApiRouteOptions> routes)
    {
        if (routes.Count == 0)
        {
            throw new InvalidOperationException(
                "Bff:ApiRoutes is empty. List every downstream API endpoint the SPA may call, each with RouteId, Path, Methods and Policy; the BFF has no default routes.");
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var route in routes)
        {
            if (string.IsNullOrWhiteSpace(route.RouteId) || string.IsNullOrWhiteSpace(route.Path))
            {
                throw new InvalidOperationException("Each Bff:ApiRoutes entry must specify a non-empty RouteId and Path.");
            }

            if (!seenIds.Add(route.RouteId))
            {
                throw new InvalidOperationException($"Bff:ApiRoutes contains RouteId '{route.RouteId}' more than once.");
            }

            if (route.Order >= BffApiPolicies.RouteNotListedOrder)
            {
                throw new InvalidOperationException(
                    $"Bff:ApiRoutes entry '{route.RouteId}' has Order {route.Order}; it must be below {BffApiPolicies.RouteNotListedOrder}, or the route_not_listed refusal would answer first and the route could never be reached.");
            }

            if (!route.Path.StartsWith('/'))
            {
                throw new InvalidOperationException($"Bff:ApiRoutes route '{route.RouteId}' Path must start with '/'.");
            }

            if (route.Path.Contains("{*", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Bff:ApiRoutes route '{route.RouteId}' uses a catch-all path ('{route.Path}'). List each endpoint explicitly; parameters such as {{id}} are allowed.");
            }

            if (route.Methods.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Bff:ApiRoutes route '{route.RouteId}' must list its allowed HTTP Methods.");
            }

            foreach (var method in route.Methods)
            {
                if (string.IsNullOrWhiteSpace(method) || !SupportedMethods.Contains(method.Trim().ToUpperInvariant()))
                {
                    throw new InvalidOperationException(
                        $"Bff:ApiRoutes route '{route.RouteId}' lists unsupported HTTP method '{method}'. Supported: {string.Join(", ", SupportedMethods)}.");
                }
            }

            if (!Enum.IsDefined(route.Policy))
            {
                throw new InvalidOperationException($"Unsupported BffApiPolicy '{route.Policy}' on route '{route.RouteId}'.");
            }
        }
    }

    public static IReadOnlyList<string> NormalizeMethods(IEnumerable<string> methods) =>
        methods.Select(m => m.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToList();
}
