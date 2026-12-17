using StrictBff.AspNetCore.Configuration;
using StrictBff.AspNetCore.Sessions;
using Microsoft.Extensions.Options;

namespace StrictBff.AspNetCore.Security;

public sealed class SecurityHeadersMiddleware(
    RequestDelegate next,
    IOptions<BffOptions> options)
{
    public const string CspNonceItemKey = "Bff.CspNonce";

    private const string CallbackTrampolineCsp =
        "default-src 'none'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    private readonly BffOptions _options = options.Value;

    public Task InvokeAsync(HttpContext context)
    {
        var nonce = BffCookieService.GenerateNonce();
        context.Items[CspNonceItemKey] = nonce;

        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            var path = context.Request.Path;

            // Enforce no-CORS invariant defensively.
            headers.Remove("Access-Control-Allow-Origin");
            headers.Remove("Access-Control-Allow-Credentials");

            headers["X-Content-Type-Options"] = "nosniff";
            headers["X-Frame-Options"] = "DENY";

            if (_options.EnableHsts)
            {
                headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains; preload";
            }

            var isCallbackArrival = path.Equals("/bff/callback", StringComparison.OrdinalIgnoreCase);
            headers["Content-Security-Policy"] = isCallbackArrival
                ? CallbackTrampolineCsp
                : BuildNoncedAppCsp(nonce);
            headers["Referrer-Policy"] = isCallbackArrival ? "no-referrer" : "strict-origin-when-cross-origin";

            var isHtmlResponse = context.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true;
            if (isHtmlResponse
                || path.StartsWithSegments("/bff", StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            {
                headers["Cache-Control"] = "no-store";
                headers["Pragma"] = "no-cache";
            }

            return Task.CompletedTask;
        });

        return next(context);
    }

    public static string GetNonce(HttpContext context) =>
        context.Items.TryGetValue(CspNonceItemKey, out var value) && value is string nonce
            ? nonce
            : throw new InvalidOperationException("CSP nonce was not initialized for the current request.");

    private static string BuildNoncedAppCsp(string nonce) =>
        $"default-src 'self'; script-src 'self' 'nonce-{nonce}'; script-src-attr 'none'; style-src-elem 'self' 'nonce-{nonce}'; style-src-attr 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
}
