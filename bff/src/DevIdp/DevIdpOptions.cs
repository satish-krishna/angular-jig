namespace DevIdp;

/// <summary>
/// Configuration for the local development identity provider. It mirrors the Keycloak realm in
/// bff/keycloak/bff-dev-realm.json so the BFF, the sample API and the e2e script work against either.
/// </summary>
public sealed class DevIdpOptions
{
    public const string SectionName = "DevIdp";

    /// <summary>Issuer URL, which must equal the address the BFF uses as its OIDC authority.</summary>
    public string Issuer { get; set; } = "http://localhost:5100/";

    /// <summary>Audience (resource) placed in every access token, as the downstream API expects.</summary>
    public string ApiAudience { get; set; } = "angular-jig-downstream-api";

    /// <summary>Access token lifetime. Short, like Keycloak's default, so local runs exercise the BFF's refresh path.</summary>
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(5);

    public List<DevIdpClient> Clients { get; set; } = [];

    public List<DevIdpUser> Users { get; set; } = [];
}

public sealed class DevIdpClient
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public List<string> RedirectUris { get; set; } = [];
    public List<string> PostLogoutRedirectUris { get; set; } = [];

    /// <summary>Roles placed in this client's client-credentials tokens, like roles granted to a Keycloak service account.</summary>
    public List<string> ServiceAccountRoles { get; set; } = [];
}

public sealed class DevIdpUser
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public List<string> Roles { get; set; } = [];
}

/// <summary>Marker type so test hosts can target this assembly with WebApplicationFactory.</summary>
public sealed class DevIdpMarker;
