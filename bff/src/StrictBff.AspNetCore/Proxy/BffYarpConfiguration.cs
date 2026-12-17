using System.Net.Http.Headers;
using System.Text;
using StrictBff.AspNetCore.Configuration;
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

    internal const string UpstreamAccessTokenItemKey = "Bff.UpstreamAccessToken";
    internal const string UpstreamGuestSessionItemKey = "Bff.UpstreamGuestSession";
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
                builderContext.AddRequestTransform(async transformContext =>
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
                        return;
                    }

                    if (transformContext.HttpContext.Items.TryGetValue(BffApiPolicies.UpstreamGuestSessionItemKey, out var guestObj)
                        && guestObj is BffSession guestSession)
                    {
                        var guestStrategy = transformContext.HttpContext.RequestServices.GetRequiredService<IGuestDownstreamAuthStrategy>();
                        await guestStrategy.ApplyAsync(guestSession, transformContext.ProxyRequest, transformContext.CancellationToken);
                    }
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

            var rawHtml = await proxyResponse.Content.ReadAsStringAsync(transformContext.CancellationToken);
            var nonce = SecurityHeadersMiddleware.GetNonce(transformContext.HttpContext);
            var rootTag = transformContext.HttpContext.RequestServices
                .GetRequiredService<IOptions<BffOptions>>().Value.SpaRootElementTag;
            var noncedHtml = SpaIndexRenderer.InjectNonce(rawHtml, nonce, rootTag);
            var bytes = Encoding.UTF8.GetBytes(noncedHtml);

            response.Headers.Remove("ETag");
            response.Headers.CacheControl = "no-store";
            response.Headers.Pragma = "no-cache";
            response.Headers.ContentLength = bytes.Length;
            await response.Body.WriteAsync(bytes, transformContext.CancellationToken);
        });
    }

    private sealed class BffProxyConfigProvider : IProxyConfigProvider
    {
        private readonly BffProxyConfig _config;

        public BffProxyConfigProvider(IOptions<BffOptions> options)
        {
            var bffOptions = options.Value;
            var routes = bffOptions.ApiRoutes.Count > 0
                ? bffOptions.ApiRoutes.Select(r => new RouteConfig
                {
                    RouteId = r.RouteId,
                    ClusterId = "downstream-api",
                    Order = r.Order,
                    Match = new RouteMatch { Path = r.Path },
                    Metadata = new Dictionary<string, string> { [BffApiPolicies.MetadataKey] = r.Policy },
                }).ToList()
                : new List<RouteConfig>
                {
                    new()
                    {
                        RouteId = "api-public",
                        ClusterId = "downstream-api",
                        Match = new RouteMatch { Path = "/api/public/{**catch-all}" },
                        Metadata = new Dictionary<string, string> { [BffApiPolicies.MetadataKey] = BffApiPolicies.AllowAnonymous },
                    },
                    new()
                    {
                        RouteId = "api-guest",
                        ClusterId = "downstream-api",
                        Match = new RouteMatch { Path = "/api/guest/{**catch-all}" },
                        Metadata = new Dictionary<string, string> { [BffApiPolicies.MetadataKey] = BffApiPolicies.GuestAutoCreate },
                    },
                    new()
                    {
                        RouteId = "api-ops",
                        ClusterId = "downstream-api",
                        Match = new RouteMatch { Path = "/api/ops/{**catch-all}" },
                        Metadata = new Dictionary<string, string> { [BffApiPolicies.MetadataKey] = BffApiPolicies.GuestOrAuthenticated },
                    },
                    new()
                    {
                        RouteId = "api-admin",
                        ClusterId = "downstream-api",
                        Match = new RouteMatch { Path = "/api/admin/{**catch-all}" },
                        Metadata = new Dictionary<string, string> { [BffApiPolicies.MetadataKey] = BffApiPolicies.AuthenticatedOnly },
                    },
                    new()
                    {
                        RouteId = "api-default",
                        ClusterId = "downstream-api",
                        Order = 100,
                        Match = new RouteMatch { Path = "/api/{**catch-all}" },
                        Metadata = new Dictionary<string, string> { [BffApiPolicies.MetadataKey] = BffApiPolicies.AuthenticatedOnly },
                    },
                };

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
                    Order = 1000,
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

                var policy = proxyFeature.Route.Config.Metadata is not null
                    && proxyFeature.Route.Config.Metadata.TryGetValue(BffApiPolicies.MetadataKey, out var configured)
                    ? configured
                    : BffApiPolicies.AuthenticatedOnly;

                var lifecycle = context.RequestServices.GetRequiredService<SessionLifecycleService>();
                var options = context.RequestServices.GetRequiredService<IOptions<BffOptions>>().Value;
                var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, context.RequestAborted);
                var isMutating = MutatingMethods.Contains(context.Request.Method);

                if (policy == BffApiPolicies.AuthenticatedOnly)
                {
                    if (session is null || session.Kind != SessionKind.Authenticated)
                    {
                        await WriteUnauthorizedAsync(
                            context,
                            "authentication_required",
                            session?.Kind == SessionKind.Guest ? "guest" : "anonymous");
                        return;
                    }
                }
                else if (policy == BffApiPolicies.GuestAutoCreate)
                {
                    if (session is null
                        && options.Guest.Enabled
                        && options.Guest.AutoCreateOnApiWrite
                        && isMutating)
                    {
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
                }
                else if (policy == BffApiPolicies.GuestOrAuthenticated)
                {
                    if (session is null)
                    {
                        await WriteUnauthorizedAsync(context, "guest_or_authentication_required", "anonymous");
                        return;
                    }
                }

                if (session?.Kind == SessionKind.Authenticated)
                {
                    var tokenResult = await lifecycle.EnsureFreshAccessTokenAsync(context, session, context.RequestAborted);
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

                    context.Items[BffApiPolicies.UpstreamGuestSessionItemKey] = session;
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
