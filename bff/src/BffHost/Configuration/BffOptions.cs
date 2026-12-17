namespace BffHost.Configuration;

public enum GuestSessionMode
{
    Lazy,
    Eager,
}

public enum GuestDownstreamAuthMode
{
    SignedGuestJwt,
    ClientCredentialsWithGuestHeader,
    TrustedHeadersOnly,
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
    public string CookieTxName { get; set; } = "__Host-bff_tx";
    public string CsrfHeaderName { get; set; } = "X-CSRF";
    public string CsrfHeaderValue { get; set; } = "1";
    public FetchMetadataPolicy FetchMetadata { get; set; } = FetchMetadataPolicy.FailClosed;
    public TimeSpan AuthTransactionTtl { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan AuthenticatedSlidingExpiration { get; set; } = TimeSpan.FromMinutes(60);
    public TimeSpan AuthenticatedAbsoluteExpiration { get; set; } = TimeSpan.FromHours(12);
    public TimeSpan RefreshSkew { get; set; } = TimeSpan.FromSeconds(60);
    public bool EnableRpInitiatedLogout { get; set; } = true;
    public string PostLogoutRedirectPath { get; set; } = "/signed-out";
    public string? SpaDevServerUrl { get; set; }
    public string DownstreamApiBaseUrl { get; set; } = "https://localhost:5002";
    public OidcOptions Oidc { get; set; } = new();
    public GuestSessionOptions Guest { get; set; } = new();
    public BffRateLimitOptions RateLimits { get; set; } = new();
}

public sealed class OidcOptions
{
    public string Authority { get; set; } = "http://localhost:8080/realms/bff-dev";
    public string ClientId { get; set; } = "angular-jig-bff";
    public string? ClientSecret { get; set; }
    public string CallbackPath { get; set; } = "/bff/callback";
    public List<string> Scopes { get; set; } = ["openid", "profile", "email", "offline_access"];
    public bool RequireHttpsMetadata { get; set; } = true;
    public List<string> BackchannelLogoutAllowedIps { get; set; } = [];
}

public sealed class GuestSessionOptions
{
    public bool Enabled { get; set; } = true;
    public GuestSessionMode Mode { get; set; } = GuestSessionMode.Lazy;
    public bool AutoCreateOnApiWrite { get; set; } = true;
    public TimeSpan SlidingExpiration { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan AbsoluteExpiration { get; set; } = TimeSpan.FromDays(7);
    public GuestDownstreamAuthMode DownstreamAuth { get; set; } = GuestDownstreamAuthMode.SignedGuestJwt;
    public string GuestJwtIssuer { get; set; } = "https://angular-jig.bff.internal";
    public string GuestJwtAudience { get; set; } = "angular-jig-downstream-api";
    public TimeSpan GuestJwtLifetime { get; set; } = TimeSpan.FromMinutes(5);
    public string ClientCredentialsScope { get; set; } = "guest";
}

public sealed class BffRateLimitOptions
{
    public int GuestPermitLimitPerMinute { get; set; } = 30;
    public int LoginPermitLimitPerMinute { get; set; } = 30;
}
