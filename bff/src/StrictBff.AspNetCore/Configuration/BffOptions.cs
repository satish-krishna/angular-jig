namespace StrictBff.AspNetCore.Configuration;

public enum GuestSessionMode
{
    Lazy,
    Eager,
}

public enum FetchMetadataPolicy
{
    FailClosed,
    FallbackToOriginAndCsrf,
}

public sealed class BffOptions
{
    public const string SectionName = "Bff";

    public string CookieSessionName { get; set; } = "__Host-bff_session";
    public string CookieTxPrefix { get; set; } = "__Host-bff_tx_";
    public string CsrfHeaderName { get; set; } = "X-CSRF";
    public string CsrfHeaderValue { get; set; } = "1";
    public FetchMetadataPolicy FetchMetadata { get; set; } = FetchMetadataPolicy.FailClosed;
    public bool EnableHsts { get; set; } = true;
    public TimeSpan AuthTransactionTtl { get; set; } = TimeSpan.FromMinutes(10);
    public int MaxPendingAuthTransactions { get; set; } = 5_000;
    public TimeSpan AuthenticatedSlidingExpiration { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan AuthenticatedAbsoluteExpiration { get; set; } = TimeSpan.FromHours(12);
    public TimeSpan RefreshSkew { get; set; } = TimeSpan.FromSeconds(60);
    public bool EnableRpInitiatedLogout { get; set; } = true;
    public string PostLogoutRedirectPath { get; set; } = "/signed-out";
    public string SignInErrorPath { get; set; } = "/sign-in";
    public string SpaRootElementTag { get; set; } = "app-root";
    public string? SpaDevServerUrl { get; set; }
    public string DownstreamApiBaseUrl { get; set; } = "https://localhost:5002";
    public List<BffApiRouteOptions> ApiRoutes { get; set; } = [];
    public List<string> KnownProxies { get; set; } = [];
    public OidcOptions Oidc { get; set; } = new();
    public GuestSessionOptions Guest { get; set; } = new();
    public SessionDataOptions SessionData { get; set; } = new();
    public BffRateLimitOptions RateLimits { get; set; } = new();
}

public sealed class BffApiRouteOptions
{
    public string RouteId { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Policy { get; set; } = "AuthenticatedOnly";
    public int? Order { get; set; }
}

public sealed class OidcOptions
{
    public string Authority { get; set; } = "http://localhost:8080/realms/bff-dev";
    public string ClientId { get; set; } = "angular-jig-bff";
    public string? ClientSecret { get; set; }
    public string CallbackPath { get; set; } = "/bff/callback";
    public List<string> Scopes { get; set; } = ["openid", "profile", "email", "offline_access"];
    public List<string> AllowedJwtAlgorithms { get; set; } = ["RS256", "ES256", "PS256"];
    public bool RequireHttpsMetadata { get; set; } = true;
    public bool IncludeLogoutHint { get; set; } = true;
    public TimeSpan JwksRefreshMinInterval { get; set; } = TimeSpan.FromMinutes(1);
    public List<string> BackchannelLogoutAllowedIps { get; set; } = [];
}

public sealed class GuestSessionOptions
{
    public bool Enabled { get; set; } = true;
    public GuestSessionMode Mode { get; set; } = GuestSessionMode.Lazy;
    public bool AutoCreateOnApiWrite { get; set; } = true;
    public TimeSpan UntouchedIdleExpiration { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan SlidingExpiration { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan AbsoluteExpiration { get; set; } = TimeSpan.FromDays(7);
    public int MaxLiveGuestSessions { get; set; } = 10_000;
    public string GuestJwtIssuer { get; set; } = "https://angular-jig.bff.internal";
    public string GuestJwtAudience { get; set; } = "angular-jig-downstream-api";
    public TimeSpan GuestJwtLifetime { get; set; } = TimeSpan.FromMinutes(5);
}

public enum SessionItemWriteMode
{
    /// <summary>Key can be set once and read multiple times; subsequent writes or deletes are rejected.</summary>
    WriteOnce,

    /// <summary>Key can be set, updated, deleted, and read multiple times.</summary>
    Mutable,
}

public sealed class SessionDataOptions
{
    public bool Enabled { get; set; } = true;
    public SessionItemWriteMode DefaultWriteMode { get; set; } = SessionItemWriteMode.Mutable;
    public bool AllowModeOverridePerKey { get; set; } = true;
    public int MaxKeysPerSession { get; set; } = 32;
    public int MaxKeyLength { get; set; } = 64;
    public int MaxValueLength { get; set; } = 2_048;
}

public sealed class BffRateLimitOptions
{
    public int GuestPermitLimitPerMinute { get; set; } = 30;
    public int LoginPermitLimitPerMinute { get; set; } = 30;
    public int BackchannelLogoutPermitLimitPerMinute { get; set; } = 60;
    public long BackchannelLogoutMaxBodyBytes { get; set; } = 16_384;
}
