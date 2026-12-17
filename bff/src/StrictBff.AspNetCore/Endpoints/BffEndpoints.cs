using StrictBff.AspNetCore.Configuration;
using StrictBff.AspNetCore.Security;
using StrictBff.AspNetCore.Sessions;
using Microsoft.Extensions.Options;

namespace StrictBff.AspNetCore.Endpoints;

public static class BffEndpoints
{
    public const string GuestRateLimitPolicy = "bff-guest";
    public const string LoginRateLimitPolicy = "bff-login";
    public const string BackchannelLogoutRateLimitPolicy = "bff-backchannel-logout";

    private const string CallbackTrampolineHtml = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="referrer" content="no-referrer" />
          <title>Completing sign-in</title>
        </head>
        <body>
          <p id="status">Completing sign-in...</p>
          <script src="/bff/callback.js" defer></script>
        </body>
        </html>
        """;

    private const string CallbackTrampolineJs = """
        (async () => {
          const params = new URLSearchParams(window.location.search);
          const payload = {
            code: params.get('code'),
            state: params.get('state'),
            iss: params.get('iss'),
            error: params.get('error'),
            errorDescription: params.get('error_description'),
          };
          const toSafeSameOrigin = (candidate) => {
            try {
              const resolved = new URL(candidate, window.location.origin);
              if (resolved.origin === window.location.origin) {
                return `${resolved.pathname}${resolved.search}${resolved.hash}`;
              }
            } catch {
              // Fall through to safe default.
            }
            return '/sign-in?error=callback_failed';
          };
          try {
            const response = await fetch('/bff/callback/complete', {
              method: 'POST',
              credentials: 'same-origin',
              headers: {
                'Content-Type': 'application/json',
                'X-CSRF': '1',
                'Accept': 'application/json',
              },
              body: JSON.stringify(payload),
            });
            const data = await response.json().catch(() => ({ redirectTo: '/sign-in?error=callback_failed' }));
            window.location.replace(toSafeSameOrigin(typeof data.redirectTo === 'string' ? data.redirectTo : '/sign-in?error=callback_failed'));
          } catch {
            window.location.replace('/sign-in?error=callback_network_error');
          }
        })();
        """;

    public static void MapBffEndpoints(this WebApplication app)
    {
        app.MapGet("/bff/session", async (
            HttpContext context,
            SessionLifecycleService lifecycle,
            CancellationToken ct) =>
        {
            var keepAlive = !string.Equals(context.Request.Query["keepAlive"], "false", StringComparison.OrdinalIgnoreCase);
            var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: keepAlive, ct);
            return Results.Ok(lifecycle.ToSessionDto(session));
        })
        .RequireUiXhr();

        app.MapPost("/bff/guest", async (
            HttpContext context,
            SessionLifecycleService lifecycle,
            IOptions<BffOptions> options,
            CancellationToken ct) =>
        {
            if (!options.Value.Guest.Enabled)
            {
                return Results.Json(new { error = "guest_sessions_disabled" }, statusCode: StatusCodes.Status403Forbidden);
            }

            var current = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, ct);
            if (current?.Kind == SessionKind.Authenticated)
            {
                return Results.Conflict(new { error = "authenticated_session_active" });
            }

            if (current?.Kind == SessionKind.Guest)
            {
                return Results.Ok(lifecycle.ToSessionDto(current));
            }

            var created = await lifecycle.CreateGuestSessionAsync(context.Response, hasWritten: false, ct);
            if (created is null)
            {
                return Results.Json(new { error = "guest_session_capacity_reached" }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            return Results.Created("/bff/session", lifecycle.ToSessionDto(created));
        })
        .RequireUiXhr()
        .RequireRateLimiting(GuestRateLimitPolicy);

        app.MapGet("/bff/login", async (
            HttpContext context,
            string? returnUrl,
            SessionLifecycleService lifecycle,
            CancellationToken ct) =>
        {
            var authorizeUrl = await lifecycle.StartLoginAsync(context, returnUrl, ct);
            if (authorizeUrl is null)
            {
                return Results.Json(new { error = "auth_transaction_capacity_reached" }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            return Results.Redirect(authorizeUrl, permanent: false);
        })
        .AllowProtocolException(
            UiAccessPolicy.ExceptionLoginNavigation,
            "Top-level browser navigation to start interactive OIDC PKCE login; enforces Sec-Fetch-Site: same-origin, rate limit, and tx cap.")
        .RequireRateLimiting(LoginRateLimitPolicy);

        app.MapGet("/bff/callback", () => Results.Content(CallbackTrampolineHtml, "text/html; charset=utf-8"))
        .AllowProtocolException(
            UiAccessPolicy.ExceptionOidcCallbackArrival,
            "Cross-site OIDC redirect arrival; performs zero cookie reads or token exchange and serves a static trampoline.");

        app.MapGet("/bff/callback.js", () => Results.Content(CallbackTrampolineJs, "application/javascript; charset=utf-8"))
        .AllowProtocolException(
            UiAccessPolicy.ExceptionCallbackScript,
            "Static script tag loaded by /bff/callback trampoline; enforces Sec-Fetch-Site: same-origin and Sec-Fetch-Dest: script.");

        app.MapPost("/bff/callback/complete", async (
            HttpContext context,
            CallbackCompleteRequest request,
            SessionLifecycleService lifecycle,
            CancellationToken ct) =>
        {
            var result = await lifecycle.CompleteLoginAsync(context, request, ct);
            if (!result.Success)
            {
                return Results.Json(
                    new CallbackCompleteResponse(result.RedirectTo, result.Error),
                    statusCode: StatusCodes.Status400BadRequest);
            }

            return Results.Ok(new CallbackCompleteResponse(result.RedirectTo));
        })
        .RequireUiXhr();

        app.MapPost("/bff/logout", async (
            HttpContext context,
            SessionLifecycleService lifecycle,
            CancellationToken ct) =>
        {
            var response = await lifecycle.LogoutAsync(context, ct);
            return Results.Ok(response);
        })
        .RequireUiXhr();

        app.MapPost("/bff/backchannel-logout", async (
            HttpContext context,
            SessionLifecycleService lifecycle,
            IOptions<BffOptions> options,
            CancellationToken ct) =>
        {
            var maxBytes = options.Value.RateLimits.BackchannelLogoutMaxBodyBytes;
            if (context.Request.ContentLength is long contentLength && contentLength > maxBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            if (!context.Request.HasFormContentType)
            {
                return Results.BadRequest(new { error = "invalid_request" });
            }

            // Read bounded form body in case Content-Length is absent (chunked transfer).
            context.Request.EnableBuffering();
            using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
            var buffer = new char[maxBytes + 1];
            var read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
            if (read > maxBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            context.Request.Body.Position = 0;
            var form = await context.Request.ReadFormAsync(ct);
            var logoutToken = form["logout_token"].ToString();
            if (string.IsNullOrWhiteSpace(logoutToken))
            {
                return Results.BadRequest(new { error = "missing_logout_token" });
            }

            var valid = await lifecycle.HandleBackchannelLogoutAsync(logoutToken, ct);
            return valid ? Results.Ok() : Results.BadRequest(new { error = "invalid_logout_token" });
        })
        .AllowProtocolException(
            UiAccessPolicy.ExceptionBackchannelLogout,
            "Server-to-server OIDC Back-Channel Logout authenticated by signed logout_token JWT, jti replay cache, rate limit, and body size cap.")
        .RequireRateLimiting(BackchannelLogoutRateLimitPolicy);
    }
}
