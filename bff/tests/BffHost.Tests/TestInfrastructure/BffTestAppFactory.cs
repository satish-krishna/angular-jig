using System.Collections.Concurrent;
using StrictBff.AspNetCore.Configuration;
using StrictBff.AspNetCore.Oidc;
using StrictBff.AspNetCore.Sessions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BffHost.Tests.TestInfrastructure;

public sealed class RecordingGuestUpgradeHandler : IGuestUpgradeHandler
{
    public ConcurrentBag<(string GuestId, string Subject)> Upgrades { get; } = [];

    public Task OnUpgradeAsync(BffSession guestSession, BffSession authenticatedSession, CancellationToken ct)
    {
        Upgrades.Add((guestSession.GuestId ?? string.Empty, authenticatedSession.User?.Subject ?? string.Empty));
        return Task.CompletedTask;
    }
}

public sealed class ControllableTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now = _now.Add(delta);
}

public sealed class BffTestAppFactory : WebApplicationFactory<Program>
{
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
        string environmentName = "Production")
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
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);
        if (!string.IsNullOrEmpty(WebRootOverride))
        {
            builder.UseWebRoot(WebRootOverride);
        }

        builder.ConfigureAppConfiguration((_, config) =>
        {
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
                .ConfigurePrimaryHttpMessageHandler(() => OidcHandler);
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
