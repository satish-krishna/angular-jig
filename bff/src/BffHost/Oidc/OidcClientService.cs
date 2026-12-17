using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BffHost.Configuration;
using BffHost.Sessions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace BffHost.Oidc;

public sealed record PkcePair(string CodeVerifier, string CodeChallenge);

public sealed record IdTokenValidationResult(UserProfile Profile, string? SessionId);

public sealed record LogoutTokenValidationResult(string? Subject, string? SessionId);

public sealed class OidcClientService
{
    public const string BackchannelHttpClientName = "OidcBackchannel";
    private const string BackchannelLogoutEventKey = "http://schemas.openid.net/event/backchannel-logout";

    private readonly BffOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OidcClientService> _logger;
    private readonly IConfigurationManager<OpenIdConnectConfiguration> _configurationManager;
    private readonly SemaphoreSlim _clientCredsLock = new(1, 1);

    private string? _cachedClientCredentialsToken;
    private DateTimeOffset _cachedClientCredentialsExpiresAt;

    public OidcClientService(
        IOptions<BffOptions> options,
        IHttpClientFactory httpClientFactory,
        TimeProvider timeProvider,
        ILogger<OidcClientService> logger)
    {
        _options = options.Value;
        _httpClientFactory = httpClientFactory;
        _timeProvider = timeProvider;
        _logger = logger;

        var authority = _options.Oidc.Authority.TrimEnd('/');
        var metadataAddress = $"{authority}/.well-known/openid-configuration";
        var httpClient = _httpClientFactory.CreateClient(BackchannelHttpClientName);
        var retriever = new HttpDocumentRetriever(httpClient)
        {
            RequireHttps = _options.Oidc.RequireHttpsMetadata,
        };

        _configurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
            metadataAddress,
            new OpenIdConnectConfigurationRetriever(),
            retriever);
    }

    public PkcePair CreatePkcePair()
    {
        Span<byte> verifierBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(verifierBytes);
        var verifier = BffCookieService.Base64UrlEncode(verifierBytes);

        Span<byte> challengeHash = stackalloc byte[32];
        SHA256.HashData(Encoding.ASCII.GetBytes(verifier), challengeHash);
        var challenge = BffCookieService.Base64UrlEncode(challengeHash);

        return new PkcePair(verifier, challenge);
    }

    public async Task<string> BuildAuthorizeUrlAsync(
        string redirectUri,
        string state,
        string nonce,
        string codeChallenge,
        CancellationToken ct)
    {
        var config = await _configurationManager.GetConfigurationAsync(ct);
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = _options.Oidc.ClientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = string.Join(' ', _options.Oidc.Scopes),
            ["state"] = state,
            ["nonce"] = nonce,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
        };

        var queryString = string.Join('&', query
            .Where(kv => !string.IsNullOrEmpty(kv.Value))
            .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value!)}"));

        var separator = config.AuthorizationEndpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{config.AuthorizationEndpoint}{separator}{queryString}";
    }

    public async Task<TokenSet> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        string redirectUri,
        CancellationToken ct)
    {
        var config = await _configurationManager.GetConfigurationAsync(ct);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = _options.Oidc.ClientId,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
        };

        if (!string.IsNullOrEmpty(_options.Oidc.ClientSecret))
        {
            form["client_secret"] = _options.Oidc.ClientSecret;
        }

        return await RequestTokensAsync(config.TokenEndpoint, form, ct);
    }

    public async Task<TokenSet?> RefreshTokenAsync(string refreshToken, CancellationToken ct)
    {
        var config = await _configurationManager.GetConfigurationAsync(ct);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = _options.Oidc.ClientId,
            ["refresh_token"] = refreshToken,
        };

        if (!string.IsNullOrEmpty(_options.Oidc.ClientSecret))
        {
            form["client_secret"] = _options.Oidc.ClientSecret;
        }

        using var client = _httpClientFactory.CreateClient(BackchannelHttpClientName);
        using var response = await client.PostAsync(config.TokenEndpoint, new FormUrlEncodedContent(form), ct);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Refresh token exchange failed with status {StatusCode}", (int)response.StatusCode);
            return null;
        }

        var payload = await response.Content.ReadFromJsonAsync<TokenEndpointResponse>(ct)
            ?? throw new InvalidOperationException("Token endpoint returned an empty payload.");

        var expiresAt = _timeProvider.GetUtcNow().AddSeconds(Math.Max(1, payload.ExpiresIn));
        return new TokenSet(
            payload.AccessToken,
            payload.RefreshToken ?? refreshToken,
            payload.IdToken,
            expiresAt);
    }

    public async Task<IdTokenValidationResult> ValidateIdTokenAsync(
        string idToken,
        string expectedNonce,
        CancellationToken ct)
    {
        var config = await _configurationManager.GetConfigurationAsync(ct);
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var validationParameters = new TokenValidationParameters
        {
            ValidIssuer = config.Issuer,
            ValidAudience = _options.Oidc.ClientId,
            IssuerSigningKeys = config.SigningKeys,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateIssuerSigningKey = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
        };

        var principal = handler.ValidateToken(idToken, validationParameters, out var validatedToken);
        var jwt = (JwtSecurityToken)validatedToken;

        var nonce = jwt.Claims.FirstOrDefault(c => c.Type == "nonce")?.Value;
        if (!BffCookieService.ConstantTimeEquals(nonce, expectedNonce))
        {
            throw new SecurityTokenValidationException("ID token nonce mismatch.");
        }

        var sub = principal.FindFirst("sub")?.Value
            ?? throw new SecurityTokenValidationException("ID token missing 'sub' claim.");
        var name = principal.FindFirst("name")?.Value
            ?? principal.FindFirst("preferred_username")?.Value;
        var email = principal.FindFirst("email")?.Value;
        var sid = principal.FindFirst("sid")?.Value;
        var roles = principal.FindAll("role")
            .Concat(principal.FindAll("roles"))
            .Select(c => c.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new IdTokenValidationResult(new UserProfile(sub, name, email, roles), sid);
    }

    public async Task<LogoutTokenValidationResult> ValidateLogoutTokenAsync(
        string logoutToken,
        CancellationToken ct)
    {
        var config = await _configurationManager.GetConfigurationAsync(ct);
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var validationParameters = new TokenValidationParameters
        {
            ValidIssuer = config.Issuer,
            ValidAudience = _options.Oidc.ClientId,
            IssuerSigningKeys = config.SigningKeys,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateIssuerSigningKey = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
        };

        var principal = handler.ValidateToken(logoutToken, validationParameters, out var validatedToken);
        var jwt = (JwtSecurityToken)validatedToken;

        if (jwt.Claims.Any(c => c.Type == "nonce"))
        {
            throw new SecurityTokenValidationException("Back-channel logout token must not contain a 'nonce' claim.");
        }

        if (!jwt.Payload.TryGetValue("events", out var eventsObj) || !HasBackchannelLogoutEvent(eventsObj))
        {
            throw new SecurityTokenValidationException("Back-channel logout token missing required event claim.");
        }

        var sub = principal.FindFirst("sub")?.Value;
        var sid = principal.FindFirst("sid")?.Value;
        if (string.IsNullOrEmpty(sub) && string.IsNullOrEmpty(sid))
        {
            throw new SecurityTokenValidationException("Back-channel logout token must contain 'sub' or 'sid'.");
        }

        return new LogoutTokenValidationResult(sub, sid);
    }

    public async Task RevokeRefreshTokenAsync(string refreshToken, CancellationToken ct)
    {
        try
        {
            var config = await _configurationManager.GetConfigurationAsync(ct);
            var revocationEndpoint = !string.IsNullOrEmpty(config.RevocationEndpoint)
                ? config.RevocationEndpoint
                : config.AdditionalData.TryGetValue("revocation_endpoint", out var ep)
                    ? ep?.ToString()
                    : null;

            if (string.IsNullOrEmpty(revocationEndpoint))
            {
                return;
            }

            var form = new Dictionary<string, string>
            {
                ["token"] = refreshToken,
                ["token_type_hint"] = "refresh_token",
                ["client_id"] = _options.Oidc.ClientId,
            };

            if (!string.IsNullOrEmpty(_options.Oidc.ClientSecret))
            {
                form["client_secret"] = _options.Oidc.ClientSecret;
            }

            using var client = _httpClientFactory.CreateClient(BackchannelHttpClientName);
            using var response = await client.PostAsync(revocationEndpoint, new FormUrlEncodedContent(form), ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Refresh token revocation returned {StatusCode}", (int)response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Best-effort refresh token revocation failed.");
        }
    }

    public async Task<string?> BuildEndSessionUrlAsync(
        string? idToken,
        string postLogoutRedirectUri,
        CancellationToken ct)
    {
        if (!_options.EnableRpInitiatedLogout)
        {
            return null;
        }

        var config = await _configurationManager.GetConfigurationAsync(ct);
        if (string.IsNullOrEmpty(config.EndSessionEndpoint))
        {
            return null;
        }

        var query = new Dictionary<string, string?>
        {
            ["client_id"] = _options.Oidc.ClientId,
            ["post_logout_redirect_uri"] = postLogoutRedirectUri,
            ["id_token_hint"] = idToken,
        };

        var queryString = string.Join('&', query
            .Where(kv => !string.IsNullOrEmpty(kv.Value))
            .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value!)}"));

        var separator = config.EndSessionEndpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{config.EndSessionEndpoint}{separator}{queryString}";
    }

    public async Task<string> AcquireClientCredentialsTokenAsync(string scope, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        if (_cachedClientCredentialsToken is not null && now < _cachedClientCredentialsExpiresAt - _options.RefreshSkew)
        {
            return _cachedClientCredentialsToken;
        }

        await _clientCredsLock.WaitAsync(ct);
        try
        {
            now = _timeProvider.GetUtcNow();
            if (_cachedClientCredentialsToken is not null && now < _cachedClientCredentialsExpiresAt - _options.RefreshSkew)
            {
                return _cachedClientCredentialsToken;
            }

            var config = await _configurationManager.GetConfigurationAsync(ct);
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _options.Oidc.ClientId,
                ["scope"] = scope,
            };

            if (!string.IsNullOrEmpty(_options.Oidc.ClientSecret))
            {
                form["client_secret"] = _options.Oidc.ClientSecret;
            }

            var tokenSet = await RequestTokensAsync(config.TokenEndpoint, form, ct);
            _cachedClientCredentialsToken = tokenSet.AccessToken;
            _cachedClientCredentialsExpiresAt = tokenSet.AccessTokenExpiresAt;
            return _cachedClientCredentialsToken;
        }
        finally
        {
            _clientCredsLock.Release();
        }
    }

    private async Task<TokenSet> RequestTokensAsync(
        string tokenEndpoint,
        Dictionary<string, string> form,
        CancellationToken ct)
    {
        using var client = _httpClientFactory.CreateClient(BackchannelHttpClientName);
        using var response = await client.PostAsync(tokenEndpoint, new FormUrlEncodedContent(form), ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"OIDC token exchange failed ({(int)response.StatusCode}): {body}");
        }

        var payload = await response.Content.ReadFromJsonAsync<TokenEndpointResponse>(ct)
            ?? throw new InvalidOperationException("OIDC token endpoint returned an empty payload.");

        var expiresAt = _timeProvider.GetUtcNow().AddSeconds(Math.Max(1, payload.ExpiresIn));
        return new TokenSet(payload.AccessToken, payload.RefreshToken, payload.IdToken, expiresAt);
    }

    private static bool HasBackchannelLogoutEvent(object eventsObj)
    {
        if (eventsObj is JsonElement element && element.ValueKind == JsonValueKind.Object)
        {
            return element.TryGetProperty(BackchannelLogoutEventKey, out _);
        }

        if (eventsObj is IDictionary<string, object> dict)
        {
            return dict.ContainsKey(BackchannelLogoutEventKey);
        }

        return false;
    }

    private sealed record TokenEndpointResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("id_token")] string? IdToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
