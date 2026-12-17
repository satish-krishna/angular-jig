namespace BffHost.Security;

public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    private const string CallbackTrampolineCsp =
        "default-src 'none'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    private const string DefaultAppCsp =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            var path = context.Request.Path;

            // Enforce no-CORS invariant defensively.
            headers.Remove("Access-Control-Allow-Origin");
            headers.Remove("Access-Control-Allow-Credentials");

            headers["X-Content-Type-Options"] = "nosniff";
            headers["X-Frame-Options"] = "DENY";

            var isCallbackArrival = path.Equals("/bff/callback", StringComparison.OrdinalIgnoreCase);
            headers["Content-Security-Policy"] = isCallbackArrival ? CallbackTrampolineCsp : DefaultAppCsp;
            headers["Referrer-Policy"] = isCallbackArrival ? "no-referrer" : "strict-origin-when-cross-origin";

            if (path.StartsWithSegments("/bff", StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            {
                headers["Cache-Control"] = "no-store";
                headers["Pragma"] = "no-cache";
            }

            return Task.CompletedTask;
        });

        return next(context);
    }
}
