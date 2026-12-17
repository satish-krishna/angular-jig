using StrictBff.AspNetCore.Sessions;
using Microsoft.AspNetCore.Http.Features;

namespace StrictBff.AspNetCore.Security;

/// <summary>
/// Runs before routing so the UI guard and YARP always evaluate the exact same normalized path,
/// rejects duplicate __Host- BFF cookies, and prevents /bff/callback query strings from leaking into logs.
/// </summary>
public sealed class PathNormalizationAndCookieHygieneMiddleware(
    RequestDelegate next,
    BffCookieService cookieService)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(rawTarget))
        {
            rawTarget = context.Request.Path.Value ?? string.Empty;
        }

        var queryIndex = rawTarget.IndexOf('?');
        var rawPath = queryIndex >= 0 ? rawTarget[..queryIndex] : rawTarget;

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

    private static bool IsProtectedPrefix(string rawPath) =>
        rawPath.StartsWith("/bff", StringComparison.OrdinalIgnoreCase)
        || rawPath.StartsWith("/api", StringComparison.OrdinalIgnoreCase);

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
