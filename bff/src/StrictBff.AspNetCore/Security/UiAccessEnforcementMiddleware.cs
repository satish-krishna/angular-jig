using StrictBff.AspNetCore.Configuration;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Model;

namespace StrictBff.AspNetCore.Security;

public sealed class UiAccessEnforcementMiddleware(
    RequestDelegate next,
    IOptions<BffOptions> options)
{
    private static readonly HashSet<string> MutatingMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        HttpMethods.Post,
        HttpMethods.Put,
        HttpMethods.Patch,
        HttpMethods.Delete,
    };

    private static readonly HashSet<string> AllowedXhrModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "cors",
        "same-origin",
    };

    private readonly BffOptions _options = options.Value;

    public async Task InvokeAsync(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        var metadata = endpoint?.Metadata.GetMetadata<BffEndpointAccessMetadata>();
        var yarpRoute = endpoint?.Metadata.GetMetadata<RouteModel>();
        var policy = ResolvePolicy(context.Request.Path, metadata, yarpRoute);

        var failure = policy switch
        {
            UiAccessPolicy.UiXhr => ValidateUiXhr(context),
            UiAccessPolicy.ExceptionLoginNavigation => ValidateLoginNavigation(context),
            UiAccessPolicy.ExceptionOidcCallbackArrival => ValidateCallbackArrival(context),
            UiAccessPolicy.ExceptionCallbackScript => ValidateCallbackScript(context),
            UiAccessPolicy.ExceptionBackchannelLogout => ValidateBackchannelLogout(context),
            UiAccessPolicy.ExceptionSpaStatic => null,
            _ => "unsupported_access_policy",
        };

        if (failure is not null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new { error = failure });
            return;
        }

        await next(context);
    }

    private static UiAccessPolicy ResolvePolicy(
        PathString path,
        BffEndpointAccessMetadata? metadata,
        RouteModel? yarpRoute)
    {
        if (metadata is not null)
        {
            return metadata.Policy;
        }

        // Enforce UI-only CSRF + Fetch Metadata on EVERY YARP downstream-api route regardless of path prefix (e.g. /graphql).
        if (string.Equals(yarpRoute?.Config.ClusterId, "downstream-api", StringComparison.Ordinal))
        {
            return UiAccessPolicy.UiXhr;
        }

        if (path.StartsWithSegments("/bff", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            return UiAccessPolicy.UiXhr;
        }

        return UiAccessPolicy.ExceptionSpaStatic;
    }

    private string? ValidateUiXhr(HttpContext context)
    {
        var request = context.Request;

        // 1. Custom CSRF header required on ALL UI XHR methods (including GET).
        if (!request.Headers.TryGetValue(_options.CsrfHeaderName, out var csrfValues)
            || !string.Equals(csrfValues.ToString(), _options.CsrfHeaderValue, StringComparison.Ordinal))
        {
            return "csrf_header_required";
        }

        // 2. Fetch Metadata (Sec-Fetch-*) cannot be forged by browser JS.
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        var fetchMode = request.Headers["Sec-Fetch-Mode"].ToString();
        var fetchDest = request.Headers["Sec-Fetch-Dest"].ToString();

        var hasFetchMetadata = !string.IsNullOrEmpty(fetchSite)
            || !string.IsNullOrEmpty(fetchMode)
            || !string.IsNullOrEmpty(fetchDest);

        if (!hasFetchMetadata)
        {
            if (_options.FetchMetadata == FetchMetadataPolicy.FailClosed)
            {
                return "fetch_metadata_required";
            }
        }
        else
        {
            if (!string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase))
            {
                return "cross_origin_fetch_blocked";
            }

            if (!AllowedXhrModes.Contains(fetchMode))
            {
                return "invalid_fetch_mode";
            }

            if (!string.Equals(fetchDest, "empty", StringComparison.OrdinalIgnoreCase))
            {
                return "invalid_fetch_destination";
            }
        }

        // 3. Exact Origin check: required on unsafe methods, and validated whenever present on GET/HEAD.
        var origin = request.Headers.Origin.ToString();
        var expectedOrigin = !string.IsNullOrWhiteSpace(_options.PublicOrigin)
            ? _options.PublicOrigin.TrimEnd('/')
            : $"{request.Scheme}://{request.Host}";
        if (MutatingMethods.Contains(request.Method))
        {
            if (string.IsNullOrEmpty(origin)
                || !string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase))
            {
                return "origin_mismatch";
            }
        }
        else if (!string.IsNullOrEmpty(origin)
            && !string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase))
        {
            return "origin_mismatch";
        }

        return null;
    }

    private string? ValidateLoginNavigation(HttpContext context)
    {
        var request = context.Request;
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        var fetchMode = request.Headers["Sec-Fetch-Mode"].ToString();
        var fetchDest = request.Headers["Sec-Fetch-Dest"].ToString();

        if (string.IsNullOrEmpty(fetchSite))
        {
            if (_options.FetchMetadata == FetchMetadataPolicy.FailClosed)
            {
                return "fetch_metadata_required";
            }

            return null;
        }

        if (!string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase))
        {
            return "cross_origin_login_blocked";
        }

        if (!string.IsNullOrEmpty(fetchMode)
            && !string.Equals(fetchMode, "navigate", StringComparison.OrdinalIgnoreCase))
        {
            return "invalid_login_fetch_mode";
        }

        if (!string.IsNullOrEmpty(fetchDest)
            && !string.Equals(fetchDest, "document", StringComparison.OrdinalIgnoreCase))
        {
            return "invalid_login_fetch_destination";
        }

        return null;
    }

    private static string? ValidateCallbackArrival(HttpContext context)
    {
        var fetchDest = context.Request.Headers["Sec-Fetch-Dest"].ToString();
        if (!string.IsNullOrEmpty(fetchDest)
            && !string.Equals(fetchDest, "document", StringComparison.OrdinalIgnoreCase))
        {
            return "invalid_callback_destination";
        }

        return null;
    }

    private string? ValidateCallbackScript(HttpContext context)
    {
        var request = context.Request;
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        var fetchDest = request.Headers["Sec-Fetch-Dest"].ToString();

        if (string.IsNullOrEmpty(fetchSite))
        {
            if (_options.FetchMetadata == FetchMetadataPolicy.FailClosed)
            {
                return "fetch_metadata_required";
            }

            return null;
        }

        if (!string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase))
        {
            return "cross_origin_script_blocked";
        }

        if (!string.IsNullOrEmpty(fetchDest)
            && !string.Equals(fetchDest, "script", StringComparison.OrdinalIgnoreCase))
        {
            return "invalid_script_destination";
        }

        return null;
    }

    private string? ValidateBackchannelLogout(HttpContext context)
    {
        var allowedIps = _options.Oidc.BackchannelLogoutAllowedIps;
        if (allowedIps.Count == 0)
        {
            return null;
        }

        var remoteIp = context.Connection.RemoteIpAddress?.ToString();
        if (string.IsNullOrEmpty(remoteIp)
            || !allowedIps.Contains(remoteIp, StringComparer.OrdinalIgnoreCase))
        {
            return "backchannel_logout_ip_not_allowed";
        }

        return null;
    }
}
