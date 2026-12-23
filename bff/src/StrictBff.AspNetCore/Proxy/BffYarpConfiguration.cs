using System.Net.Http.Headers;
using System.Text;
using StrictBff.AspNetCore.Configuration;
using StrictBff.AspNetCore.Oidc;
using StrictBff.AspNetCore.Security;
using StrictBff.AspNetCore.Sessions;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Transforms;
using Yarp.ReverseProxy.Transforms.Builder;

namespace StrictBff.AspNetCore.Proxy;

public static class BffApiPolicies
{
    public const string MetadataKey = "BffApiPolicy";
    public const string AllowAnonymous = "AllowAnonymous";
    public const string GuestOrAuthenticated = "GuestOrAuthenticated";
    public const string GuestAutoCreate = "GuestAutoCreate";
    public const string AuthenticatedOnly = "AuthenticatedOnly";

    /// <summary>
    /// Endpoint order of the /api refusal: after every listed API route (whatever its configured Order)
    /// and before the SPA dev-server catch-all, which uses int.MaxValue.
    /// </summary>
    public const int RouteNotListedOrder = int.MaxValue - 1;

    internal const string UpstreamAccessTokenItemKey = "Bff.UpstreamAccessToken";
    internal const string UpstreamAppTokenItemKey = "Bff.UpstreamAppToken";
    internal const string BffEmittedSetCookiesItemKey = "Bff.EmittedSetCookies";
}

public static class BffYarpConfiguration
{
    private static readonly HashSet<string> MutatingMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        HttpMethods.Post,
        HttpMethods.Put,
        HttpMethods.Patch,
        HttpMethods.Delete,
    };

    public static IServiceCollection AddBffReverseProxy(this IServiceCollection services)
    {
        services.AddSingleton<IProxyConfigProvider, BffProxyConfigProvider>();

        services
            .AddReverseProxy()
            .AddTransforms(builderContext =>
            {
                if (builderContext.Route.ClusterId == "spa-dev")
                {
                    ConfigureSpaDevTransforms(builderContext);
                    return;
                }

                if (builderContext.Route.ClusterId != "downstream-api")
                {
                    return;
                }

                // Do not let YARP's default Append forwarders relay client-supplied Forwarded/X-Forwarded-* headers.
                builderContext.UseDefaultForwarders = false;

                // Inbound hygiene: strip cookies, auth, internal BFF/guest headers, and client-supplied Forwarded headers.
                builderContext.AddRequestTransform(transformContext =>
                {
                    transformContext.ProxyRequest.Headers.Remove("Cookie");
                    transformContext.ProxyRequest.Headers.Authorization = null;
                    transformContext.ProxyRequest.Headers.Remove("Forwarded");

                    var untrustedHeaders = transformContext.ProxyRequest.Headers
                        .Select(h => h.Key)
                        .Where(k => k.StartsWith("X-Bff-", StringComparison.OrdinalIgnoreCase)
                            || k.StartsWith("X-Guest-", StringComparison.OrdinalIgnoreCase)
                            || k.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    foreach (var header in untrustedHeaders)
                    {
                        transformContext.ProxyRequest.Headers.Remove(header);
                    }

                    if (transformContext.HttpContext.Items.TryGetValue(BffApiPolicies.UpstreamAccessTokenItemKey, out var tokenObj)
                        && tokenObj is string accessToken)
                    {
                        transformContext.ProxyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                        transformContext.ProxyRequest.Headers.TryAddWithoutValidation("X-Bff-Session-Kind", "authenticated");
                        return ValueTask.CompletedTask;
                    }

                    if (transformContext.HttpContext.Items.TryGetValue(BffApiPolicies.UpstreamAppTokenItemKey, out var appTokenObj)
                        && appTokenObj is string appToken)
                    {
                        // Guests call as the BFF itself (ADR-0004): nothing identifying the guest goes downstream.
                        transformContext.ProxyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", appToken);
                        transformContext.ProxyRequest.Headers.TryAddWithoutValidation("X-Bff-Session-Kind", "guest");
                    }

                    return ValueTask.CompletedTask;
                });

                // Outbound hygiene: strip any Set-Cookie added by the downstream API while preserving BFF-emitted cookies.
                builderContext.AddResponseTransform(transformContext =>
                {
                    var responseHeaders = transformContext.HttpContext.Response.Headers;
                    responseHeaders.Remove("Access-Control-Allow-Origin");
                    responseHeaders.Remove("Access-Control-Allow-Credentials");

                    if (transformContext.HttpContext.Items.TryGetValue(BffApiPolicies.BffEmittedSetCookiesItemKey, out var allowedObj)
                        && allowedObj is Microsoft.Extensions.Primitives.StringValues allowedCookies
                        && allowedCookies.Count > 0)
                    {
                        responseHeaders["Set-Cookie"] = allowedCookies;
                    }
                    else
                    {
                        responseHeaders.Remove("Set-Cookie");
                    }

                    return ValueTask.CompletedTask;
                });
            });

        return services;
    }

    private static void ConfigureSpaDevTransforms(TransformBuilderContext builderContext)
    {
        builderContext.AddRequestTransform(transformContext =>
        {
            // Never leak BFF session cookies or auth headers to the local SPA dev server.
            transformContext.ProxyRequest.Headers.Remove("Cookie");
            transformContext.ProxyRequest.Headers.Authorization = null;

            // Request uncompressed HTML so the BFF can stamp per-request CSP nonces cleanly.
            if (!transformContext.HttpContext.WebSockets.IsWebSocketRequest
                && HttpMethods.IsGet(transformContext.HttpContext.Request.Method))
            {
                var accept = transformContext.HttpContext.Request.Headers.Accept.ToString();
                if (string.IsNullOrEmpty(accept) || accept.Contains("text/html", StringComparison.OrdinalIgnoreCase))
                {
                    transformContext.ProxyRequest.Headers.Remove("Accept-Encoding");
                    transformContext.ProxyRequest.Headers.Remove("If-None-Match");
                    transformContext.ProxyRequest.Headers.Remove("If-Modified-Since");
                }
            }

            return ValueTask.CompletedTask;
        });

        builderContext.AddResponseTransform(async transformContext =>
        {
            var response = transformContext.HttpContext.Response;
            response.Headers.Remove("Set-Cookie");
            response.Headers.Remove("Access-Control-Allow-Origin");
            response.Headers.Remove("Access-Control-Allow-Credentials");

            var proxyResponse = transformContext.ProxyResponse;
            if (proxyResponse is null
                || !proxyResponse.IsSuccessStatusCode
                || HttpMethods.IsHead(transformContext.HttpContext.Request.Method))
            {
                return;
            }

            var mediaType = proxyResponse.Content.Headers.ContentType?.MediaType;
            if (!string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
                || proxyResponse.Content.Headers.ContentEncoding.Count > 0)
            {
                return;
            }

            transformContext.SuppressResponseBody = true;

            var bffOptions = transformContext.HttpContext.RequestServices.GetRequiredService<IOptions<BffOptions>>().Value;
            var maxBytes = Math.Max(64 * 1024, bffOptions.MaxDevProxyHtmlBytes);
            var rawHtml = await ReadBoundedUtf8Async(proxyResponse.Content, maxBytes, transformContext.CancellationToken);
            if (rawHtml is null)
            {
                response.StatusCode = StatusCodes.Status502BadGateway;
                response.ContentType = "application/json";
                await response.WriteAsJsonAsync(new { error = "spa_dev_html_too_large" }, transformContext.CancellationToken);
                return;
            }

            var nonce = SecurityHeadersMiddleware.GetNonce(transformContext.HttpContext);
            var noncedHtml = SpaIndexRenderer.InjectNonce(rawHtml, nonce, bffOptions.SpaRootElementTag);
            var bytes = Encoding.UTF8.GetBytes(noncedHtml);

            response.Headers.Remove("ETag");
            response.Headers.CacheControl = "no-store";
            response.Headers.Pragma = "no-cache";
            response.Headers.ContentLength = bytes.Length;
            await response.Body.WriteAsync(bytes, transformContext.CancellationToken);
        });
    }

    private static async Task<string?> ReadBoundedUtf8Async(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long knownLength && knownLength > maxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private sealed class BffProxyConfigProvider : IProxyConfigProvider
    {
        private readonly BffProxyConfig _config;

        public BffProxyConfigProvider(IOptions<BffOptions> options)
        {
            var bffOptions = options.Value;
            BffApiRouteValidator.Validate(bffOptions.ApiRoutes);

            var routes = new List<RouteConfig>();
            foreach (var r in bffOptions.ApiRoutes)
            {
                routes.Add(new RouteConfig
                {
                    RouteId = r.RouteId,
                    ClusterId = "downstream-api",
                    Order = r.Order,
                    Match = new RouteMatch
                    {
                        Path = r.Path,
                        Methods = BffApiRouteValidator.NormalizeMethods(r.Methods),
                    },
                    Metadata = new Dictionary<string, string> { [BffApiPolicies.MetadataKey] = r.Policy.ToString() },
                });
            }

            var clusters = new List<ClusterConfig>
            {
                new()
                {
                    ClusterId = "downstream-api",
                    Destinations = new Dictionary<string, DestinationConfig>
                    {
                        ["primary"] = new() { Address = bffOptions.DownstreamApiBaseUrl },
                    },
                },
            };

            if (!string.IsNullOrWhiteSpace(bffOptions.SpaDevServerUrl))
            {
                routes.Add(new RouteConfig
                {
                    RouteId = "spa-dev-proxy",
                    ClusterId = "spa-dev",
                    // Last of all: the unlisted-API refusal (BffApiPolicies.RouteNotListedOrder) must match /api first.
                    Order = int.MaxValue,
                    Match = new RouteMatch { Path = "/{**catch-all}" },
                });

                clusters.Add(new ClusterConfig
                {
                    ClusterId = "spa-dev",
                    Destinations = new Dictionary<string, DestinationConfig>
                    {
                        ["ng-serve"] = new() { Address = bffOptions.SpaDevServerUrl },
                    },
                });
            }

            _config = new BffProxyConfig(routes, clusters);
        }

        public IProxyConfig GetConfig() => _config;
    }

    private sealed class BffProxyConfig(IReadOnlyList<RouteConfig> routes, IReadOnlyList<ClusterConfig> clusters) : IProxyConfig
    {
        private readonly CancellationTokenSource _cts = new();

        public IReadOnlyList<RouteConfig> Routes => routes;
        public IReadOnlyList<ClusterConfig> Clusters => clusters;
        public Microsoft.Extensions.Primitives.IChangeToken ChangeToken =>
            new Microsoft.Extensions.Primitives.CancellationChangeToken(_cts.Token);
    }

    public static void MapBffReverseProxy(this WebApplication app)
    {
        app.MapReverseProxy(proxyPipeline =>
        {
            proxyPipeline.Use(async (context, next) =>
            {
                var proxyFeature = context.GetReverseProxyFeature();
                if (proxyFeature.Route.Config.ClusterId != "downstream-api")
                {
                    await next();
                    return;
                }

                // Fail closed: any missing or unrecognized policy string is enforced as AuthenticatedOnly.
                var policy = proxyFeature.Route.Config.Metadata is not null
                    && proxyFeature.Route.Config.Metadata.TryGetValue(BffApiPolicies.MetadataKey, out var configured)
                    && Enum.TryParse<BffApiPolicy>(configured, ignoreCase: false, out var parsedPolicy)
                    && Enum.IsDefined(parsedPolicy)
                    ? parsedPolicy
                    : BffApiPolicy.AuthenticatedOnly;

                var lifecycle = context.RequestServices.GetRequiredService<SessionLifecycleService>();
                var options = context.RequestServices.GetRequiredService<IOptions<BffOptions>>().Value;
                var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, context.RequestAborted);
                var isMutating = MutatingMethods.Contains(context.Request.Method);

                switch (policy)
                {
                    case BffApiPolicy.AllowAnonymous:
                        break;

                    case BffApiPolicy.GuestAutoCreate:
                        if (session is null
                            && options.Guest.Enabled
                            && options.Guest.AutoCreateOnApiWrite
                            && isMutating)
                        {
                            var guestRateLimiter = context.RequestServices.GetRequiredService<GuestCreationRateLimiter>();
                            if (!guestRateLimiter.TryAcquire(context.Connection.RemoteIpAddress))
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                context.Response.ContentType = "application/json";
                                await context.Response.WriteAsJsonAsync(new { error = "guest_rate_limit_exceeded" });
                                return;
                            }

                            session = await lifecycle.CreateGuestSessionAsync(
                                context.Response,
                                hasWritten: true,
                                context.RequestAborted);
                            if (session is null)
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                context.Response.ContentType = "application/json";
                                await context.Response.WriteAsJsonAsync(new { error = "guest_session_capacity_reached" });
                                return;
                            }
                        }

                        if (session is null)
                        {
                            await WriteUnauthorizedAsync(context, "guest_or_authentication_required", "anonymous");
                            return;
                        }
                        break;

                    case BffApiPolicy.GuestOrAuthenticated:
                        if (session is null)
                        {
                            await WriteUnauthorizedAsync(context, "guest_or_authentication_required", "anonymous");
                            return;
                        }
                        break;

                    case BffApiPolicy.AuthenticatedOnly:
                    default:
                        if (session is null || session.Kind != SessionKind.Authenticated)
                        {
                            await WriteUnauthorizedAsync(
                                context,
                                "authentication_required",
                                session?.Kind == SessionKind.Guest ? "guest" : "anonymous");
                            return;
                        }
                        break;
                }

                if (session?.Kind == SessionKind.Authenticated)
                {
                    var tokenResult = await lifecycle.EnsureFreshAccessTokenAsync(context, session, context.RequestAborted);
                    if (tokenResult.RefreshUnavailable)
                    {
                        // The session is kept: this is the IdP being unreachable, not the user being signed out.
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        context.Response.Headers.RetryAfter = "5";
                        context.Response.ContentType = "application/json";
                        await context.Response.WriteAsJsonAsync(new { error = "token_refresh_unavailable" });
                        return;
                    }

                    if (!tokenResult.Success || string.IsNullOrEmpty(tokenResult.AccessToken))
                    {
                        await WriteUnauthorizedAsync(context, "session_expired", "anonymous");
                        return;
                    }

                    context.Items[BffApiPolicies.UpstreamAccessTokenItemKey] = tokenResult.AccessToken;
                }
                else if (session?.Kind == SessionKind.Guest)
                {
                    if (isMutating && !session.HasWritten)
                    {
                        session = await lifecycle.MarkGuestWrittenAsync(session, context.RequestAborted);
                    }

                    var appToken = await context.RequestServices
                        .GetRequiredService<GuestAppTokenProvider>()
                        .GetAccessTokenAsync(context.RequestAborted);
                    if (appToken is null)
                    {
                        // The guest session is kept: the IdP refusing the BFF's own token is not the guest's fault.
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        context.Response.Headers.RetryAfter = "5";
                        context.Response.ContentType = "application/json";
                        await context.Response.WriteAsJsonAsync(new { error = "app_token_unavailable" });
                        return;
                    }

                    context.Items[BffApiPolicies.UpstreamAppTokenItemKey] = appToken;
                }

                // Snapshot any Set-Cookie emitted by BffHost (e.g., lazy guest creation) before YARP copies downstream headers.
                if (context.Response.Headers.TryGetValue("Set-Cookie", out var bffCookies) && bffCookies.Count > 0)
                {
                    context.Items[BffApiPolicies.BffEmittedSetCookiesItemKey] = bffCookies;
                }

                await next();
            });
        });
    }

    private static async Task WriteUnauthorizedAsync(HttpContext context, string error, string sessionKind)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new
        {
            error,
            sessionKind,
            loginUrl = "/bff/login",
        });
    }
}
