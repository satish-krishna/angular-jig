using System.Text;

using StrictBff.AspNetCore.Security;

namespace StrictBff.AspNetCore.Proxy;

/// <summary>
/// Refuses any /api request that no Bff:ApiRoutes entry lists, by path or by method. It sits after
/// every listed route and before the SPA dev-server catch-all, so an unlisted endpoint fails loudly
/// in both static and dev-proxy hosting instead of being forwarded somewhere.
/// </summary>
internal static partial class RouteNotListedEndpoint
{
    private const int MaxLoggedLength = 200;

    public static void MapRouteNotListed(this WebApplication app)
    {
        // Declared explicitly rather than inherited from the /api path default, so narrowing that
        // default can never leave this endpoint unguarded.
        app.Map("/api/{**unlisted}", async (HttpContext context, ILoggerFactory loggerFactory) =>
            {
                var logger = loggerFactory.CreateLogger("StrictBff.AspNetCore.RouteNotListed");
                LogRouteNotListed(
                    logger,
                    Sanitize(context.Request.Method),
                    Sanitize(context.Request.Path.Value));

                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new { error = "route_not_listed" });
            })
            .RequireUiXhr()
            .WithOrder(BffApiPolicies.RouteNotListedOrder)
            .WithDisplayName("BFF unlisted API refusal");
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Refused unlisted API request {Method} {Path}. To allow it, add an entry with this Path and Method to Bff:ApiRoutes in the BFF host configuration.")]
    private static partial void LogRouteNotListed(ILogger logger, string method, string path);

    /// <summary>Replaces control characters and truncates, so a request cannot forge or flood log lines.</summary>
    internal static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var limit = Math.Min(value.Length, MaxLoggedLength);
        var builder = new StringBuilder(limit + 3);
        for (var i = 0; i < limit; i++)
        {
            var c = value[i];
            builder.Append(char.IsControl(c) ? '_' : c);
        }

        if (value.Length > MaxLoggedLength)
        {
            builder.Append("...");
        }

        return builder.ToString();
    }
}
