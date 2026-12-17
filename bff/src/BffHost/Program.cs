using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using BffHost.Configuration;
using BffHost.Endpoints;
using BffHost.Oidc;
using BffHost.Proxy;
using BffHost.Security;
using BffHost.Sessions;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<BffOptions>(builder.Configuration.GetSection(BffOptions.SectionName));

builder.Services.AddDataProtection();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient(OidcClientService.BackchannelHttpClientName);

builder.Services.AddSingleton<ISessionStore, InMemorySessionStore>();
builder.Services.AddSingleton<IAuthTransactionStore, InMemoryAuthTransactionStore>();
builder.Services.AddSingleton<IJtiReplayCache, InMemoryJtiReplayCache>();
builder.Services.AddSingleton<ISessionRefreshLock, KeyedSemaphoreSessionRefreshLock>();
builder.Services.AddSingleton<ITokenProtector, DataProtectionTokenProtector>();
builder.Services.AddSingleton<BffCookieService>();
builder.Services.AddSingleton<GuestJwtSigningKeyProvider>();
builder.Services.AddSingleton<OidcClientService>();
builder.Services.AddSingleton<IGuestDownstreamAuthStrategy, SignedGuestJwtAuthStrategy>();
builder.Services.AddSingleton<IGuestUpgradeHandler, DefaultGuestUpgradeHandler>();
builder.Services.AddScoped<SessionLifecycleService>();

builder.Services.AddRateLimiter(limiterOptions =>
{
    limiterOptions.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    limiterOptions.AddPolicy(BffEndpoints.GuestRateLimitPolicy, context =>
    {
        var opts = context.RequestServices.GetRequiredService<IOptions<BffOptions>>().Value;
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: GetRateLimitPartitionKey(context.Connection.RemoteIpAddress),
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
            partitionKey: GetRateLimitPartitionKey(context.Connection.RemoteIpAddress),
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
            partitionKey: GetRateLimitPartitionKey(context.Connection.RemoteIpAddress),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = opts.RateLimits.BackchannelLogoutPermitLimitPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });
    });
});

builder.Services.AddBffReverseProxy();

var app = builder.Build();
var runtimeOptions = app.Services.GetRequiredService<IOptions<BffOptions>>().Value;

// ForwardedHeaders trusts ONLY explicitly configured proxies (never arbitrary client headers).
var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
};
forwardedHeadersOptions.KnownIPNetworks.Clear();
forwardedHeadersOptions.KnownProxies.Clear();
foreach (var proxyIp in runtimeOptions.KnownProxies)
{
    if (IPAddress.TryParse(proxyIp, out var parsed))
    {
        forwardedHeadersOptions.KnownProxies.Add(parsed);
    }
}

app.UseForwardedHeaders(forwardedHeadersOptions);
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseMiddleware<PathNormalizationAndCookieHygieneMiddleware>();
app.UseRouting();
app.UseRateLimiter();
app.UseMiddleware<UiAccessEnforcementMiddleware>();

app.MapBffEndpoints();
app.MapBffReverseProxy();

if (string.IsNullOrWhiteSpace(runtimeOptions.SpaDevServerUrl))
{
    string ResolveIndexPath() => Path.Combine(
        app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot"),
        "index.html");

    // Serve index.html through SpaIndexRenderer so every HTML response gets a fresh CSP nonce & no-store.
    app.MapGet("/", (HttpContext context) => SpaIndexRenderer.WriteNoncedIndexAsync(context, ResolveIndexPath()))
        .AllowProtocolException(
            UiAccessPolicy.ExceptionSpaStatic,
            "SPA entry point serving per-request nonced index.html with zero session writes.");

    app.MapGet("/index.html", (HttpContext context) => SpaIndexRenderer.WriteNoncedIndexAsync(context, ResolveIndexPath()))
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

        await SpaIndexRenderer.WriteNoncedIndexAsync(context, ResolveIndexPath());
    })
    .AllowProtocolException(
        UiAccessPolicy.ExceptionSpaStatic,
        "SPA client-side route fallback serving per-request nonced index.html for non-/bff and non-/api requests.");
}

app.Run();

static string GetRateLimitPartitionKey(IPAddress? address)
{
    if (address is null)
    {
        return "unknown";
    }

    if (address.IsIPv4MappedToIPv6)
    {
        address = address.MapToIPv4();
    }

    if (address.AddressFamily == AddressFamily.InterNetwork)
    {
        return address.ToString();
    }

    if (address.AddressFamily == AddressFamily.InterNetworkV6)
    {
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8); // Mask to /64 prefix
        return $"{new IPAddress(bytes)}/64";
    }

    return address.ToString();
}

public partial class Program;
