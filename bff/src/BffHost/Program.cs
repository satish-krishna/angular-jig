using System.Threading.RateLimiting;
using BffHost.Configuration;
using BffHost.Endpoints;
using BffHost.Oidc;
using BffHost.Proxy;
using BffHost.Security;
using BffHost.Sessions;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<BffOptions>(builder.Configuration.GetSection(BffOptions.SectionName));

builder.Services.AddDataProtection();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient(OidcClientService.BackchannelHttpClientName);

builder.Services.AddSingleton<ISessionStore, InMemorySessionStore>();
builder.Services.AddSingleton<IAuthTransactionStore, InMemoryAuthTransactionStore>();
builder.Services.AddSingleton<ISessionRefreshLock, KeyedSemaphoreSessionRefreshLock>();
builder.Services.AddSingleton<ITokenProtector, DataProtectionTokenProtector>();
builder.Services.AddSingleton<BffCookieService>();
builder.Services.AddSingleton<GuestJwtSigningKeyProvider>();
builder.Services.AddSingleton<OidcClientService>();
builder.Services.AddSingleton<IGuestDownstreamAuthStrategy, ConfiguredGuestDownstreamAuthStrategy>();
builder.Services.AddSingleton<IGuestUpgradeHandler, DefaultGuestUpgradeHandler>();
builder.Services.AddScoped<SessionLifecycleService>();

builder.Services.AddRateLimiter(limiterOptions =>
{
    limiterOptions.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    limiterOptions.AddPolicy(BffEndpoints.GuestRateLimitPolicy, context =>
    {
        var opts = context.RequestServices.GetRequiredService<IOptions<BffOptions>>().Value;
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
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
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = opts.RateLimits.LoginPermitLimitPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });
    });
});

builder.Services.AddBffReverseProxy();

var app = builder.Build();
var runtimeOptions = app.Services.GetRequiredService<IOptions<BffOptions>>().Value;

app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseRouting();
app.UseRateLimiter();
app.UseMiddleware<UiAccessEnforcementMiddleware>();

app.MapBffEndpoints();
app.MapBffReverseProxy();

if (string.IsNullOrWhiteSpace(runtimeOptions.SpaDevServerUrl))
{
    app.UseDefaultFiles();
    app.UseStaticFiles(new StaticFileOptions
    {
        OnPrepareResponse = ctx =>
        {
            if (ctx.File.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Context.Response.Headers.CacheControl = "no-cache";
            }
            else
            {
                ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            }
        },
    });

    app.MapFallback(async context =>
    {
        if (context.Request.Path.StartsWithSegments("/bff", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { error = "not_found" });
            return;
        }

        var indexPath = Path.Combine(app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot"), "index.html");
        if (!File.Exists(indexPath))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { error = "spa_bundle_not_built" });
            return;
        }

        context.Response.Headers.CacheControl = "no-cache";
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(indexPath);
    })
    .AllowProtocolException(
        UiAccessPolicy.ExceptionSpaStatic,
        "SPA client-side route fallback serving static index.html for non-/bff and non-/api HTML requests.");
}

app.Run();

public partial class Program;
