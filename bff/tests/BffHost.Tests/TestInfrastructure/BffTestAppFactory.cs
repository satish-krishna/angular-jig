using System.Collections.Concurrent;
using StrictBff.AspNetCore.Configuration;
using StrictBff.AspNetCore.Oidc;
using StrictBff.AspNetCore.Sessions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BffHost.Tests.TestInfrastructure;

public sealed class RecordingGuestUpgradeHandler : IGuestUpgradeHandler
{
    public ConcurrentBag<(string GuestId, string Subject)> Upgrades { get; } = [];

    public Task<BffSession> OnUpgradeAsync(BffSession guestSession, BffSession authenticatedSession, CancellationToken ct)
    {
        Upgrades.Add((guestSession.GuestId ?? string.Empty, authenticatedSession.User?.Subject ?? string.Empty));
        return Task.FromResult(authenticatedSession);
    }
}

public sealed class ControllableTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now = _now.Add(delta);
}

public sealed record TestApiRoute(string RouteId, string Path, string[] Methods, string Policy);

public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<(LogLevel Level, string Category, string Message)> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(CapturingLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                provider.Entries.Enqueue((logLevel, category, formatter(state, exception)));
            }
        }
    }
}

public sealed class BffTestAppFactory : WebApplicationFactory<Program>
{
    /// <summary>
    /// The routes the BFF tests exercise. Most of them are not AppApi's: these tests run against
    /// DownstreamEchoServer, a catch-all that answers every path by echoing the request, so a route here
    /// only has to be listed for the BFF to forward it. /api/ops/profile is the echo route the BFF tests
    /// read the forwarded Authorization header from. api-guest-actions is a GuestAutoCreate write route
    /// that exists only here, because AppApi has no guest write endpoint.
    /// </summary>
    public static IReadOnlyList<TestApiRoute> SampleRoutes { get; } =
    [
        new("api-public-ping", "/api/public/ping", ["GET"], "AllowAnonymous"),
        new("api-ops-profile", "/api/ops/profile", ["GET"], "GuestOrAuthenticated"),
        new("api-ops-assets", "/api/ops/assets", ["GET"], "GuestOrAuthenticated"),
        new("api-guest-actions", "/api/guest/actions", ["POST"], "GuestAutoCreate"),
        new("api-admin-secrets", "/api/admin/secrets", ["GET"], "AuthenticatedOnly"),
    ];

    public CapturingLoggerProvider Logs { get; } = new();
    public IReadOnlyList<TestApiRoute> ApiRoutes { get; }
    public Func<HttpMessageHandler>? IdpBackchannelHandler { get; }

    public InProcessOidcHandler OidcHandler { get; } = new();
    public RecordingGuestUpgradeHandler UpgradeHandler { get; } = new();
    public ControllableTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
    public string DownstreamBaseUrl { get; }
    public GuestSessionMode GuestMode { get; }
    public bool AutoCreateOnApiWrite { get; }
    public int MaxLiveGuestSessions { get; }
    public int MaxPendingAuthTransactions { get; }
    public string? WebRootOverride { get; }
    public string? SpaDevServerUrl { get; }
    public IReadOnlyDictionary<string, string?>? ExtraConfig { get; }
    public string EnvironmentName { get; }

    public BffTestAppFactory(
        string downstreamBaseUrl,
        GuestSessionMode guestMode = GuestSessionMode.Lazy,
        bool autoCreateOnApiWrite = true,
        int maxLiveGuestSessions = 10_000,
        int maxPendingAuthTransactions = 5_000,
        string? webRootOverride = null,
        string? spaDevServerUrl = null,
        IReadOnlyDictionary<string, string?>? extraConfig = null,
        string environmentName = "Production",
        IReadOnlyList<TestApiRoute>? apiRoutes = null,
        Func<HttpMessageHandler>? idpBackchannelHandler = null)
    {
        DownstreamBaseUrl = downstreamBaseUrl;
        GuestMode = guestMode;
        AutoCreateOnApiWrite = autoCreateOnApiWrite;
        MaxLiveGuestSessions = maxLiveGuestSessions;
        MaxPendingAuthTransactions = maxPendingAuthTransactions;
        WebRootOverride = webRootOverride;
        SpaDevServerUrl = spaDevServerUrl;
        ExtraConfig = extraConfig;
        EnvironmentName = environmentName;
        ApiRoutes = apiRoutes ?? SampleRoutes;
        IdpBackchannelHandler = idpBackchannelHandler;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);
        if (!string.IsNullOrEmpty(WebRootOverride))
        {
            builder.UseWebRoot(WebRootOverride);
        }

        builder.ConfigureLogging(logging => logging.AddProvider(Logs));

        builder.ConfigureAppConfiguration((_, config) =>
        {
            // Tests own the whole configuration: BffHost's appsettings*.json would otherwise merge
            // into list-valued settings such as Bff:ApiRoutes, which an override cannot remove.
            foreach (var jsonSource in config.Sources.OfType<JsonConfigurationSource>().ToList())
            {
                config.Sources.Remove(jsonSource);
            }

            var values = new Dictionary<string, string?>
            {
                ["AllowedHosts"] = "app.test",
                ["Bff:DownstreamApiBaseUrl"] = DownstreamBaseUrl,
                ["Bff:SpaDevServerUrl"] = SpaDevServerUrl ?? "",
                ["Bff:FetchMetadata"] = "FailClosed",
                ["Bff:EnableHsts"] = "true",
                ["Bff:MaxPendingAuthTransactions"] = MaxPendingAuthTransactions.ToString(),
                ["Bff:Oidc:Authority"] = InProcessOidcHandler.Issuer,
                ["Bff:Oidc:ClientId"] = InProcessOidcHandler.ClientId,
                ["Bff:Oidc:ClientSecret"] = InProcessOidcHandler.ClientSecret,
                ["Bff:Oidc:RequireHttpsMetadata"] = "true",
                ["Bff:Oidc:IncludeLogoutHint"] = "true",
                ["Bff:Guest:Enabled"] = "true",
                ["Bff:Guest:Mode"] = GuestMode.ToString(),
                ["Bff:Guest:AutoCreateOnApiWrite"] = AutoCreateOnApiWrite.ToString(),
                ["Bff:Guest:MaxLiveGuestSessions"] = MaxLiveGuestSessions.ToString(),
                ["Bff:RateLimits:GuestPermitLimitPerMinute"] = "1000",
                ["Bff:RateLimits:LoginPermitLimitPerMinute"] = "1000",
                ["Bff:RateLimits:BackchannelLogoutPermitLimitPerMinute"] = "1000",
            };

            for (var i = 0; i < ApiRoutes.Count; i++)
            {
                var route = ApiRoutes[i];
                values[$"Bff:ApiRoutes:{i}:RouteId"] = route.RouteId;
                values[$"Bff:ApiRoutes:{i}:Path"] = route.Path;
                values[$"Bff:ApiRoutes:{i}:Policy"] = route.Policy;
                for (var m = 0; m < route.Methods.Length; m++)
                {
                    values[$"Bff:ApiRoutes:{i}:Methods:{m}"] = route.Methods[m];
                }
            }

            if (ExtraConfig is not null)
            {
                foreach (var kv in ExtraConfig)
                {
                    values[kv.Key] = kv.Value;
                }
            }

            config.AddInMemoryCollection(values);
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IGuestUpgradeHandler>(UpgradeHandler);

            services.AddHttpClient(OidcClientService.BackchannelHttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => IdpBackchannelHandler?.Invoke() ?? OidcHandler);
        });
    }

    public HttpClient CreateHttpsClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://app.test"),
        AllowAutoRedirect = false,
        HandleCookies = false,
    });

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            OidcHandler.Dispose();
        }
    }
}
