using System.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using StrictBff.AspNetCore.Configuration;
using StrictBff.AspNetCore.Sessions;

namespace StrictBff.AspNetCore.Security;

/// <summary>
/// Runs before routing so the UI guard and YARP always evaluate the exact same normalized path
/// across /bff, /api, and any configured ApiRoutes prefixes, rejects duplicate __Host-Http- BFF cookies,
/// and scrubs /bff/callback query strings from distributed tracing spans.
/// </summary>
public sealed class PathNormalizationAndCookieHygieneMiddleware(
    RequestDelegate next,
    BffCookieService cookieService,
    IOptions<BffOptions> options)
{
    private readonly string[] _protectedPrefixes = BuildProtectedPrefixes(options.Value);
    private readonly string _callbackPath = options.Value.Oidc.CallbackPath;

    public async Task InvokeAsync(HttpContext context)
    {
        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(rawTarget))
        {
            rawTarget = context.Request.Path.Value ?? string.Empty;
        }

        var queryIndex = rawTarget.IndexOf('?');
        var rawPath = queryIndex >= 0 ? rawTarget[..queryIndex] : rawTarget;

        // Scrub OAuth callback query strings (code/state) from active telemetry spans.
        if (string.Equals(rawPath, _callbackPath, StringComparison.OrdinalIgnoreCase)
            && Activity.Current is { } activity)
        {
            activity.SetTag("url.query", null);
            activity.SetTag("http.target", rawPath);
        }

        if (IsProtectedPrefix(rawPath) && HasAmbiguousPathEncoding(rawPath))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new { error = "invalid_request_path" });
            return;
        }

        if (cookieService.HasDuplicateBffCookies(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new { error = "duplicate_bff_cookie" });
            return;
        }

        await next(context);
    }

    private bool IsProtectedPrefix(string rawPath)
    {
        foreach (var prefix in _protectedPrefixes)
        {
            if (rawPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] BuildProtectedPrefixes(BffOptions options)
    {
        var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "/bff", "/api" };
        foreach (var route in options.ApiRoutes)
        {
            if (string.IsNullOrWhiteSpace(route.Path))
            {
                continue;
            }

            // Protect the route's whole first segment (/graphql for /graphql/query), not just the listed
            // path: an ambiguous encoding aimed at a sibling of a listed endpoint must be rejected too.
            var trimmed = route.Path.TrimStart('/');
            var segmentEnd = trimmed.IndexOfAny(['/', '{']);
            var firstSegment = segmentEnd >= 0 ? trimmed[..segmentEnd] : trimmed;
            if (firstSegment.Length > 0)
            {
                prefixes.Add("/" + firstSegment);
            }
        }

        return prefixes.ToArray();
    }

    public static bool HasAmbiguousPathEncoding(string rawPath)
    {
        if (string.IsNullOrEmpty(rawPath))
        {
            return false;
        }

        return rawPath.Contains("//", StringComparison.Ordinal)
            || rawPath.Contains('\\')
            || rawPath.Contains("..", StringComparison.Ordinal)
            || rawPath.Contains("%2f", StringComparison.OrdinalIgnoreCase)
            || rawPath.Contains("%5c", StringComparison.OrdinalIgnoreCase)
            || rawPath.Contains("%2e", StringComparison.OrdinalIgnoreCase);
    }
}
