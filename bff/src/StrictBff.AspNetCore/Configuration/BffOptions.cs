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

public enum BffApiPolicy
{
    AllowAnonymous,
    GuestOrAuthenticated,
    GuestAutoCreate,
    AuthenticatedOnly,
}

public sealed class BffOptions
{
    public const string SectionName = "Bff";

    /// <summary>
    /// Session cookie name. Must start with <c>__Host-Http-</c> (RFC 10017 section 6.1): on top of
    /// __Host- (Secure, Path=/, no Domain), browsers refuse to let page script set such a cookie.
    /// </summary>
    public string CookieSessionName { get; set; } = "__Host-Http-bff_session";

    /// <summary>Prefix of the per-login transaction cookies. Must start with <c>__Host-Http-</c>.</summary>
    public string CookieTxPrefix { get; set; } = "__Host-Http-bff_tx_";
    public string CsrfHeaderName { get; set; } = "X-CSRF";
    public string CsrfHeaderValue { get; set; } = "1";
    public FetchMetadataPolicy FetchMetadata { get; set; } = FetchMetadataPolicy.FailClosed;
    public bool EnableHsts { get; set; } = true;
    public string? PublicOrigin { get; set; }
    public TimeSpan AuthTransactionTtl { get; set; } = TimeSpan.FromMinutes(5);
    public int MaxPendingAuthTransactions { get; set; } = 50_000;
    public int MaxPendingAuthTransactionsPerIp { get; set; } = 10;
    public TimeSpan AuthenticatedSlidingExpiration { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan AuthenticatedAbsoluteExpiration { get; set; } = TimeSpan.FromHours(12);
    public TimeSpan RefreshSkew { get; set; } = TimeSpan.FromSeconds(60);
    public bool EnableRpInitiatedLogout { get; set; } = true;
    public string PostLogoutRedirectPath { get; set; } = "/signed-out";
    public string SignInErrorPath { get; set; } = "/sign-in";
    public string SpaRootElementTag { get; set; } = "app-root";
    public string? SpaDevServerUrl { get; set; }
    public int MaxDevProxyHtmlBytes { get; set; } = 2 * 1024 * 1024;
    public string DownstreamApiBaseUrl { get; set; } = "https://localhost:5002";
    public List<BffApiRouteOptions> ApiRoutes { get; set; } = [];
    /// <summary>
    /// Exact IP addresses of the reverse proxies whose X-Forwarded-For and X-Forwarded-Proto are
    /// trusted. Empty (the default) means forwarded headers are ignored and the connection's own
    /// address keys every per-client limit. Behind a TLS-terminating proxy, list it here, or its
    /// network in <see cref="KnownNetworks"/>.
    /// </summary>
    public List<string> KnownProxies { get; set; } = [];

    /// <summary>
    /// Networks in CIDR form (for example 10.240.0.0/16) whose addresses are trusted proxies, for an
    /// ingress whose addresses change. Same rules as <see cref="KnownProxies"/>.
    /// </summary>
    public List<string> KnownNetworks { get; set; } = [];

    /// <summary>
    /// How many proxy hops to read from X-Forwarded-For, right to left (default 1). A CDN in front of
    /// an ingress is 2, and each hop's address must then be a known proxy or inside a known network.
    /// </summary>
    public int ForwardLimit { get; set; } = 1;
    public OidcOptions Oidc { get; set; } = new();
    public GuestSessionOptions Guest { get; set; } = new();
    public SessionDataOptions SessionData { get; set; } = new();
    public BffRateLimitOptions RateLimits { get; set; } = new();
}

/// <summary>
/// One explicitly listed downstream API endpoint (RFC 10017 section 6.1.3.6). The path may contain
/// route parameters such as <c>{id}</c> but never a catch-all, and the allowed HTTP methods must be
/// listed. Requests under <c>/api</c> that match no entry are refused with 404 <c>route_not_listed</c>.
/// </summary>
public sealed class BffApiRouteOptions
{
    public string RouteId { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public List<string> Methods { get; set; } = [];
    public BffApiPolicy Policy { get; set; } = BffApiPolicy.AuthenticatedOnly;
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

    /// <summary>
    /// Timeout for every call to the identity provider (discovery, token, revocation). Short, so a
    /// hung IdP turns into a prompt 503 instead of requests waiting on it for HttpClient's 100 s default.
    /// </summary>
    public TimeSpan BackchannelTimeout { get; set; } = TimeSpan.FromSeconds(10);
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

    /// <summary>
    /// Scopes requested for the BFF's client-credentials token, which every guest call carries
    /// downstream (ADR-0004). Empty requests the client's default scopes.
    /// </summary>
    public List<string> DownstreamScopes { get; set; } = [];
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

    /// <summary>Default write mode for server-only ISessionDataService writes when no mode is passed.</summary>
    public SessionItemWriteMode ServerDefaultWriteMode { get; set; } = SessionItemWriteMode.Mutable;

    /// <summary>
    /// Explicit server-configured allowlist mapping client-writable keys (exposed via /bff/session/items/*)
    /// to their BFF-enforced write mode (WriteOnce or Mutable). The browser never chooses write mode.
    /// </summary>
    public Dictionary<string, SessionItemWriteMode> ClientAllowedKeys { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// When false (default), only keys explicitly present in ClientAllowedKeys may be written via /bff/session/items/*.
    /// When true, unlisted keys are also permitted using ClientDefaultWriteMode (still BFF-enforced, never caller-chosen).
    /// </summary>
    public bool AllowUnlistedClientKeys { get; set; } = false;

    /// <summary>BFF-enforced write mode applied to unlisted client keys when AllowUnlistedClientKeys is true.</summary>
    public SessionItemWriteMode ClientDefaultWriteMode { get; set; } = SessionItemWriteMode.WriteOnce;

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
