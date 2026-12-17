using System.Text.RegularExpressions;

namespace BffHost.Security;

/// <summary>
/// Stamps the per-request cryptographic CSP nonce into Angular's built index.html
/// (<app-root ngCspNonce="..."> and nonce="..." on script/style tags) so the SPA runs
/// without 'unsafe-inline' in script-src or style-src.
/// </summary>
public static partial class SpaIndexRenderer
{
    public static string InjectNonce(string html, string nonce)
    {
        var stamped = AppRootRegex().Replace(html, $"<app-root ngCspNonce=\"{nonce}\"$1>");
        stamped = ScriptTagRegex().Replace(stamped, match =>
            match.Value.Contains("nonce=", StringComparison.OrdinalIgnoreCase)
                ? match.Value
                : $"<script nonce=\"{nonce}\"{match.Groups[1].Value}>");
        stamped = StyleTagRegex().Replace(stamped, match =>
            match.Value.Contains("nonce=", StringComparison.OrdinalIgnoreCase)
                ? match.Value
                : $"<style nonce=\"{nonce}\"{match.Groups[1].Value}>");
        return stamped;
    }

    public static async Task WriteNoncedIndexAsync(HttpContext context, string indexPath)
    {
        if (!File.Exists(indexPath))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new { error = "spa_bundle_not_built" });
            return;
        }

        var nonce = SecurityHeadersMiddleware.GetNonce(context);
        var rawHtml = await File.ReadAllTextAsync(indexPath, context.RequestAborted);
        var noncedHtml = InjectNonce(rawHtml, nonce);

        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(noncedHtml, context.RequestAborted);
    }

    [GeneratedRegex("<app-root([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppRootRegex();

    [GeneratedRegex("<script([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScriptTagRegex();

    [GeneratedRegex("<style([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StyleTagRegex();
}
