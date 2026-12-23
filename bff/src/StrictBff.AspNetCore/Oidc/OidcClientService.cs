using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using StrictBff.AspNetCore.Configuration;
using StrictBff.AspNetCore.Sessions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace StrictBff.AspNetCore.Oidc;

public sealed record PkcePair(string CodeVerifier, string CodeChallenge);

public sealed record CodeExchangeResult(TokenSet Tokens, string? RawIdToken);

public sealed record IdTokenValidationResult(UserProfile Profile, string? SessionId);

public sealed record LogoutTokenValidationResult(string? Subject, string? SessionId);

public enum RefreshOutcome
{
    Refreshed,

    /// <summary>The IdP rejected the refresh token itself (invalid_grant): the session must end.</summary>
    InvalidGrant,

    /// <summary>Any other failure. The grant may still be valid, so the session is kept.</summary>
    Unavailable,
}

public sealed record RefreshResult(RefreshOutcome Outcome, TokenSet? Tokens)
{
    public static RefreshResult InvalidGrant { get; } = new(RefreshOutcome.InvalidGrant, null);
    public static RefreshResult Unavailable { get; } = new(RefreshOutcome.Unavailable, null);

    public static RefreshResult Refreshed(TokenSet tokens) => new(RefreshOutcome.Refreshed, tokens);
}

public sealed class OidcClientService
{
    public const string BackchannelHttpClientName = "OidcBackchannel";
    private const string BackchannelLogoutEventKey = "http://schemas.openid.net/event/backchannel-logout";

    private readonly BffOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IJtiReplayCache _jtiReplayCache;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OidcClientService> _logger;
    private readonly ConfigurationManager<OpenIdConnectConfiguration> _configurationManager;

    public OidcClientService(
        IOptions<BffOptions> options,
        IHttpClientFactory httpClientFactory,
        IJtiReplayCache jtiReplayCache,
        TimeProvider timeProvider,
        ILogger<OidcClientService> logger)
    {
        _options = options.Value;
        _httpClientFactory = httpClientFactory;
        _jtiReplayCache = jtiReplayCache;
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
            retriever)
        {
            RefreshInterval = _options.Oidc.JwksRefreshMinInterval,
        };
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

    public async Task<bool> ValidateCallbackIssuerAsync(string? issParameter, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(issParameter))
        {
            return true; // IdP did not send RFC 9207 iss parameter.
        }

        var config = await _configurationManager.GetConfigurationAsync(ct);
        return string.Equals(issParameter, config.Issuer, StringComparison.Ordinal);
    }

    public async Task<CodeExchangeResult> ExchangeCodeAsync(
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

        AddClientAuthentication(form);

        using var client = _httpClientFactory.CreateClient(BackchannelHttpClientName);
        using var response = await client.PostAsync(config.TokenEndpoint, new FormUrlEncodedContent(form), ct);
        if (!response.IsSuccessStatusCode)
        {
            string? oauthErrorCode = null;
            try
            {
                using var doc = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(ct),
                    cancellationToken: ct);
                if (doc.RootElement.TryGetProperty("error", out var errorProp) && errorProp.ValueKind == JsonValueKind.String)
                {
                    oauthErrorCode = errorProp.GetString();
                }
            }
            catch
            {
                // Ignore unparseable error payloads; never include raw IdP bodies in exceptions/logs.
            }

            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(oauthErrorCode)
                    ? $"OIDC token exchange failed with status {(int)response.StatusCode}."
                    : $"OIDC token exchange failed with status {(int)response.StatusCode} ({oauthErrorCode}).");
        }

        var payload = await response.Content.ReadFromJsonAsync<TokenEndpointResponse>(ct)
            ?? throw new InvalidOperationException("OIDC token endpoint returned an empty payload.");

        var expiresAt = _timeProvider.GetUtcNow().AddSeconds(Math.Max(1, payload.ExpiresIn));
        var tokens = new TokenSet(payload.AccessToken, payload.RefreshToken, expiresAt);
        return new CodeExchangeResult(tokens, payload.IdToken);
    }

    /// <summary>
    /// Adds client authentication to a token, revocation or other back-channel request. Startup
    /// validation guarantees a client credential exists; this is the single place a different
    /// method such as private_key_jwt would plug in.
    /// </summary>
    private void AddClientAuthentication(IDictionary<string, string> form)
    {
        form["client_secret"] = _options.Oidc.ClientSecret!;
    }

    /// <summary>
    /// Redeems a refresh token. Only <see cref="RefreshOutcome.InvalidGrant"/> means the grant is
    /// gone and the session must end (RFC 10017 section 6.1.2.2). Timeouts, network errors, 429,
    /// 5xx and every other OAuth error are reported as <see cref="RefreshOutcome.Unavailable"/>, so
    /// a passing IdP outage or a BFF misconfiguration does not sign the user out.
    /// </summary>
    public async Task<RefreshResult> RefreshTokenAsync(string refreshToken, CancellationToken ct)
    {
        try
        {
            var config = await _configurationManager.GetConfigurationAsync(ct);
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = _options.Oidc.ClientId,
                ["refresh_token"] = refreshToken,
            };

            AddClientAuthentication(form);

            using var client = _httpClientFactory.CreateClient(BackchannelHttpClientName);
            using var response = await client.PostAsync(config.TokenEndpoint, new FormUrlEncodedContent(form), ct);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var oauthError = await ReadOAuthErrorAsync(response, ct);
                if (string.Equals(oauthError, "invalid_grant", StringComparison.Ordinal))
                {
                    _logger.LogInformation("Refresh token rejected with invalid_grant; ending the session.");
                    return RefreshResult.InvalidGrant;
                }

                if (string.Equals(oauthError, "invalid_client", StringComparison.Ordinal))
                {
                    _logger.LogError(
                        "Refresh token exchange failed with invalid_client (status {StatusCode}): the BFF's client credentials or client registration are misconfigured. Sessions are kept.",
                        status);
                }
                else
                {
                    _logger.LogWarning(
                        "Refresh token exchange failed temporarily with status {StatusCode} and OAuth error {OAuthError}; keeping the session.",
                        status,
                        oauthError ?? "none");
                }

                return RefreshResult.Unavailable;
            }

            var payload = await response.Content.ReadFromJsonAsync<TokenEndpointResponse>(ct)
                ?? throw new InvalidOperationException("Token endpoint returned an empty payload.");

            var expiresAt = _timeProvider.GetUtcNow().AddSeconds(Math.Max(1, payload.ExpiresIn));
            return RefreshResult.Refreshed(new TokenSet(
                payload.AccessToken,
                payload.RefreshToken ?? refreshToken,
                expiresAt));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or JsonException)
        {
            // OperationCanceledException without our token cancelled is an HttpClient timeout.
            _logger.LogWarning(ex, "Refresh token exchange could not reach the identity provider; keeping the session.");
            return RefreshResult.Unavailable;
        }
    }

    /// <summary>
    /// Requests the BFF's own access token with the client_credentials grant (ADR-0004). Returns
    /// null on any failure; the caller answers 503 and tries again on the next guest call.
    /// invalid_client is logged as an error because it means the BFF is misconfigured.
    /// </summary>
    public async Task<AppToken?> RequestClientCredentialsTokenAsync(IReadOnlyCollection<string> scopes, CancellationToken ct)
    {
        try
        {
            var config = await _configurationManager.GetConfigurationAsync(ct);
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _options.Oidc.ClientId,
            };

            if (scopes.Count > 0)
            {
                form["scope"] = string.Join(' ', scopes);
            }

            AddClientAuthentication(form);

            using var client = _httpClientFactory.CreateClient(BackchannelHttpClientName);
            using var response = await client.PostAsync(config.TokenEndpoint, new FormUrlEncodedContent(form), ct);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var oauthError = await ReadOAuthErrorAsync(response, ct);
                if (string.Equals(oauthError, "invalid_client", StringComparison.Ordinal)
                    || string.Equals(oauthError, "unauthorized_client", StringComparison.Ordinal))
                {
                    _logger.LogError(
                        "The identity provider refused the BFF's client-credentials request with {OAuthError} (status {StatusCode}): check the client secret and that the client may use the client_credentials grant. Guest API calls fail until this is fixed.",
                        oauthError,
                        status);
                }
                else
                {
                    _logger.LogWarning(
                        "Client-credentials token request failed with status {StatusCode} and OAuth error {OAuthError}.",
                        status,
                        oauthError ?? "none");
                }

                return null;
            }

            var payload = await response.Content.ReadFromJsonAsync<TokenEndpointResponse>(ct)
                ?? throw new InvalidOperationException("Token endpoint returned an empty payload.");
            return new AppToken(payload.AccessToken, _timeProvider.GetUtcNow().AddSeconds(Math.Max(1, payload.ExpiresIn)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or JsonException)
        {
            _logger.LogWarning(ex, "Client-credentials token request could not reach the identity provider.");
            return null;
        }
    }

    private static async Task<string?> ReadOAuthErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String
                ? error.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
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
            ValidAlgorithms = _options.Oidc.AllowedJwtAlgorithms,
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
            ValidAlgorithms = _options.Oidc.AllowedJwtAlgorithms,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateIssuerSigningKey = true,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
        };

        var principal = handler.ValidateToken(logoutToken, validationParameters, out var validatedToken);
        var jwt = (JwtSecurityToken)validatedToken;

        // Per OIDC Back-Channel Logout 1.0 §2.4, reject non-logout explicit JWT typ headers.
        if (!string.IsNullOrEmpty(jwt.Header.Typ)
            && !string.Equals(jwt.Header.Typ, "logout+jwt", StringComparison.OrdinalIgnoreCase))
        {
            throw new SecurityTokenValidationException("Back-channel logout token has invalid 'typ' header.");
        }

        if (jwt.Claims.Any(c => c.Type == "nonce"))
        {
            throw new SecurityTokenValidationException("Back-channel logout token must not contain a 'nonce' claim.");
        }

        if (!jwt.Payload.TryGetValue("events", out var eventsObj) || !HasBackchannelLogoutEvent(eventsObj))
        {
            throw new SecurityTokenValidationException("Back-channel logout token missing required event claim.");
        }

        var jti = jwt.Id;
        if (string.IsNullOrWhiteSpace(jti))
        {
            throw new SecurityTokenValidationException("Back-channel logout token missing required 'jti' claim.");
        }

        var expiry = new DateTimeOffset(jwt.ValidTo, TimeSpan.Zero).AddMinutes(2);
        var recorded = await _jtiReplayCache.TryRecordAsync(jti, expiry, ct);
        if (!recorded)
        {
            throw new SecurityTokenValidationException("Back-channel logout token 'jti' replay detected.");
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

            AddClientAuthentication(form);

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

    /// <summary>
    /// Builds RP-Initiated Logout URL WITHOUT id_token_hint so no token ever enters a browser URL.
    /// Uses client_id, post_logout_redirect_uri, and optional logout_hint.
    /// </summary>
    public async Task<string?> BuildEndSessionUrlAsync(
        string? logoutHint,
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
            ["logout_hint"] = _options.Oidc.IncludeLogoutHint ? logoutHint : null,
        };

        var queryString = string.Join('&', query
            .Where(kv => !string.IsNullOrEmpty(kv.Value))
            .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value!)}"));

        var separator = config.EndSessionEndpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{config.EndSessionEndpoint}{separator}{queryString}";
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
