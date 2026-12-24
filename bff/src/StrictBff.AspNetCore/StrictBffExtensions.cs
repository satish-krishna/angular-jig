using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using StrictBff.AspNetCore.Configuration;
using StrictBff.AspNetCore.Endpoints;
using StrictBff.AspNetCore.Oidc;
using StrictBff.AspNetCore.Proxy;
using StrictBff.AspNetCore.Security;
using StrictBff.AspNetCore.Sessions;

namespace StrictBff.AspNetCore;

public interface IStrictBffBuilder
{
    IServiceCollection Services { get; }
}

public static class StrictBffExtensions
{
    public static IStrictBffBuilder AddStrictBff(
        this IServiceCollection services,
        IConfigurationSection configurationSection)
    {
        services.Configure<BffOptions>(configurationSection);
        return RegisterCoreServices(services);
    }

    public static IStrictBffBuilder AddStrictBff(
        this IServiceCollection services,
        Action<BffOptions> configure)
    {
        services.Configure(configure);
        return RegisterCoreServices(services);
    }

    public static IStrictBffBuilder AddSessionStore<TStore>(this IStrictBffBuilder builder)
        where TStore : class, ISessionStore
    {
        builder.Services.Replace(ServiceDescriptor.Singleton<ISessionStore, TStore>());
        return builder;
    }

    public static IStrictBffBuilder AddAuthTransactionStore<TStore>(this IStrictBffBuilder builder)
        where TStore : class, IAuthTransactionStore
    {
        builder.Services.Replace(ServiceDescriptor.Singleton<IAuthTransactionStore, TStore>());
        return builder;
    }

    public static IStrictBffBuilder AddRefreshLock<TLock>(this IStrictBffBuilder builder)
        where TLock : class, ISessionRefreshLock
    {
        builder.Services.Replace(ServiceDescriptor.Singleton<ISessionRefreshLock, TLock>());
        return builder;
    }

    public static IStrictBffBuilder AddJtiReplayCache<TCache>(this IStrictBffBuilder builder)
        where TCache : class, IJtiReplayCache
    {
        builder.Services.Replace(ServiceDescriptor.Singleton<IJtiReplayCache, TCache>());
        return builder;
    }

    public static IStrictBffBuilder AddGuestUpgradeHandler<THandler>(this IStrictBffBuilder builder)
        where THandler : class, IGuestUpgradeHandler
    {
        builder.Services.AddSingleton<IGuestUpgradeHandler, THandler>();
        return builder;
    }

    public static WebApplication UseStrictBff(this WebApplication app)
    {
        var runtimeOptions = app.Services.GetRequiredService<IOptions<BffOptions>>().Value;
        ValidateRuntimeOptions(runtimeOptions, app.Environment);

        // Forwarded headers rewrite Connection.RemoteIpAddress, which keys every per-client limit, so
        // they are read only from a proxy the deployment names. ForwardedHeadersMiddleware trusts every
        // sender when both of its lists are empty, so with no Bff:KnownProxies and no Bff:KnownNetworks
        // it is not added at all.
        if (runtimeOptions.KnownProxies.Count > 0 || runtimeOptions.KnownNetworks.Count > 0)
        {
            var forwardedHeadersOptions = new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
                ForwardLimit = runtimeOptions.ForwardLimit,
            };
            forwardedHeadersOptions.KnownIPNetworks.Clear();
            forwardedHeadersOptions.KnownProxies.Clear();
            foreach (var proxyIp in runtimeOptions.KnownProxies)
            {
                forwardedHeadersOptions.KnownProxies.Add(IPAddress.Parse(proxyIp));
            }

            foreach (var network in runtimeOptions.KnownNetworks)
            {
                forwardedHeadersOptions.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
            }

            app.UseForwardedHeaders(forwardedHeadersOptions);
        }

        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseMiddleware<PathNormalizationAndCookieHygieneMiddleware>();
        app.UseRouting();
        app.UseRateLimiter();
        app.UseMiddleware<UiAccessEnforcementMiddleware>();
        return app;
    }

    private static void ValidateRuntimeOptions(BffOptions options, IWebHostEnvironment environment)
    {
        foreach (var (key, name) in new[]
        {
            ("Bff:CookieSessionName", options.CookieSessionName),
            ("Bff:CookieTxPrefix", options.CookieTxPrefix),
        })
        {
            if (string.IsNullOrEmpty(name) || !name.StartsWith(BffCookieService.RequiredPrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{key} is '{name}'; it must start with '{BffCookieService.RequiredPrefix}' (RFC 10017 section 6.1), so browsers refuse to let page script set the cookie.");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.PublicOrigin))
        {
            if (!Uri.TryCreate(options.PublicOrigin, UriKind.Absolute, out var originUri)
                || (originUri.Scheme != Uri.UriSchemeHttps && originUri.Scheme != Uri.UriSchemeHttp)
                || !string.IsNullOrEmpty(originUri.PathAndQuery.TrimStart('/')))
            {
                throw new InvalidOperationException("Bff:PublicOrigin must be a valid origin (scheme://host[:port]) without a path or query.");
            }
        }

        foreach (var proxyIp in options.KnownProxies)
        {
            if (!IPAddress.TryParse(proxyIp, out _))
            {
                throw new InvalidOperationException(
                    $"Bff:KnownProxies holds '{proxyIp}', which is not an IP address. Each entry must be the exact address of a trusted reverse proxy.");
            }
        }

        foreach (var network in options.KnownNetworks)
        {
            if (!network.Contains('/') || !System.Net.IPNetwork.TryParse(network, out _))
            {
                throw new InvalidOperationException(
                    $"Bff:KnownNetworks holds '{network}', which is not a network in CIDR form such as 10.240.0.0/16.");
            }
        }

        if (options.ForwardLimit < 1)
        {
            throw new InvalidOperationException($"Bff:ForwardLimit is {options.ForwardLimit}; it must be at least 1.");
        }

        ValidateClientAuthentication(options.Oidc, environment);
        BffApiRouteValidator.Validate(options.ApiRoutes);
    }

    /// <summary>
    /// The BFF is always a confidential client (RFC 10017 section 6.1.3.1). Client authentication is
    /// validated here in one place so another method (for example private_key_jwt) can be added
    /// alongside client_secret without touching the callers.
    /// </summary>
    private static void ValidateClientAuthentication(OidcOptions oidc, IWebHostEnvironment environment)
    {
        if (string.IsNullOrWhiteSpace(oidc.ClientSecret))
        {
            throw new InvalidOperationException(
                "Bff:Oidc:ClientSecret is required: the BFF must authenticate to the identity provider as a confidential client in every environment.");
        }

        if (environment.IsDevelopment())
        {
            return;
        }

        if (string.Equals(oidc.ClientSecret, DevPlaceholderClientSecret, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Bff:Oidc:ClientSecret must not use the development placeholder secret in non-Development environments.");
        }

        if (!oidc.RequireHttpsMetadata)
        {
            throw new InvalidOperationException(
                "Bff:Oidc:RequireHttpsMetadata must be true in non-Development environments.");
        }
    }

    private const string DevPlaceholderClientSecret = "bff-dev-secret-change-in-prod";

    public static WebApplication MapStrictBff(this WebApplication app)
    {
        var runtimeOptions = app.Services.GetRequiredService<IOptions<BffOptions>>().Value;

        app.MapBffEndpoints();
        app.MapBffReverseProxy();
        app.MapRouteNotListed();

        if (string.IsNullOrWhiteSpace(runtimeOptions.SpaDevServerUrl))
        {
            string ResolveIndexPath() => Path.Combine(
                app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot"),
                "index.html");

            var rootElementTag = runtimeOptions.SpaRootElementTag;

            app.MapGet("/", (HttpContext context) =>
                SpaIndexRenderer.WriteNoncedIndexAsync(context, ResolveIndexPath(), rootElementTag))
                .AllowProtocolException(
                    UiAccessPolicy.ExceptionSpaStatic,
                    "SPA entry point serving per-request nonced index.html with zero session writes.");

            app.MapGet("/index.html", (HttpContext context) =>
                SpaIndexRenderer.WriteNoncedIndexAsync(context, ResolveIndexPath(), rootElementTag))
                .AllowProtocolException(
                    UiAccessPolicy.ExceptionSpaStatic,
                    "SPA index.html served with per-request CSP nonce and zero session writes.");

            app.UseWhen(
                ctx => !ctx.Request.Path.Equals("/index.html", StringComparison.OrdinalIgnoreCase),
                staticApp => staticApp.UseStaticFiles(new StaticFileOptions
                {
                    OnPrepareResponse = ctx =>
                    {
                        ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                    },
                }));

            app.MapFallback(async context =>
            {
                if (context.Request.Path.StartsWithSegments("/bff", StringComparison.OrdinalIgnoreCase)
                    || context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    await context.Response.WriteAsJsonAsync(new { error = "not_found" });
                    return;
                }

                await SpaIndexRenderer.WriteNoncedIndexAsync(context, ResolveIndexPath(), rootElementTag);
            })
            .AllowProtocolException(
                UiAccessPolicy.ExceptionSpaStatic,
                "SPA client-side route fallback serving per-request nonced index.html for non-/bff and non-/api requests.");
        }

        return app;
    }

    private static IStrictBffBuilder RegisterCoreServices(IServiceCollection services)
    {
        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(OidcClientService.BackchannelHttpClientName)
            .ConfigureHttpClient((sp, client) =>
                client.Timeout = sp.GetRequiredService<IOptions<BffOptions>>().Value.Oidc.BackchannelTimeout);

        services.TryAddSingleton<ISessionStore, InMemorySessionStore>();
        services.TryAddSingleton<IAuthTransactionStore, InMemoryAuthTransactionStore>();
        services.TryAddSingleton<IJtiReplayCache, InMemoryJtiReplayCache>();
        services.TryAddSingleton<ISessionRefreshLock, KeyedSemaphoreSessionRefreshLock>();
        services.TryAddSingleton<ITokenProtector, DataProtectionTokenProtector>();
        services.TryAddSingleton<BffCookieService>();
        services.TryAddSingleton<GuestCreationRateLimiter>();
        services.TryAddSingleton<OidcClientService>();
        services.TryAddSingleton<GuestAppTokenProvider>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IGuestUpgradeHandler, DefaultGuestUpgradeHandler>());
        services.TryAddScoped<SessionLifecycleService>();
        services.TryAddScoped<ISessionDataService, SessionDataService>();

        services.AddRateLimiter(limiterOptions =>
        {
            limiterOptions.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            limiterOptions.AddPolicy(BffEndpoints.GuestRateLimitPolicy, context =>
            {
                var opts = context.RequestServices.GetRequiredService<IOptions<BffOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: BffClientPartitioning.GetClientPartitionKey(context.Connection.RemoteIpAddress),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = opts.RateLimits.GuestPermitLimitPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    });
            });

            limiterOptions.AddPolicy(BffEndpoints.LoginRateLimitPolicy, context =>
            {
                var opts = context.RequestServices.GetRequiredService<IOptions<BffOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: BffClientPartitioning.GetClientPartitionKey(context.Connection.RemoteIpAddress),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = opts.RateLimits.LoginPermitLimitPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    });
            });

            limiterOptions.AddPolicy(BffEndpoints.BackchannelLogoutRateLimitPolicy, context =>
            {
                var opts = context.RequestServices.GetRequiredService<IOptions<BffOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: BffClientPartitioning.GetClientPartitionKey(context.Connection.RemoteIpAddress),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = opts.RateLimits.BackchannelLogoutPermitLimitPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    });
            });
        });

        services.AddBffReverseProxy();
        return new StrictBffBuilder(services);
    }

    private sealed class StrictBffBuilder(IServiceCollection services) : IStrictBffBuilder
    {
        public IServiceCollection Services { get; } = services;
    }
}
