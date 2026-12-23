using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StrictBff.AspNetCore.Sessions;
using Microsoft.IdentityModel.Tokens;

namespace BffHost.Tests.TestInfrastructure;

public sealed class InProcessOidcHandler : HttpMessageHandler
{
    public const string Issuer = "https://idp.test";
    public const string ClientId = "angular-jig-bff";
    public const string ClientSecret = "test-secret";

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly RsaSecurityKey _signingKey;
    private readonly SigningCredentials _signingCredentials;
    private readonly ConcurrentDictionary<string, IssuedCode> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RefreshRecord> _refreshTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<string> _revokedTokens = [];

    private int _refreshCallCount;
    private int _tokenSequence;

    public int RefreshCallCount => Volatile.Read(ref _refreshCallCount);
    public IReadOnlyCollection<string> RevokedTokens => _revokedTokens;
    public TimeSpan RefreshDelay { get; set; } = TimeSpan.Zero;
    public bool FailNextRefresh { get; set; }

    /// <summary>
    /// When set, every refresh_token grant returns this response, or throws whatever it throws
    /// (for example HttpRequestException for a network failure). Clear it to let refreshes succeed.
    /// </summary>
    public Func<HttpResponseMessage>? RefreshFailure { get; set; }

    public static HttpResponseMessage OAuthError(HttpStatusCode status, string error) =>
        JsonResponse(status, new { error });
    public int AccessTokenLifetimeSeconds { get; set; } = 300;

    private int _clientCredentialsCallCount;

    /// <summary>Number of client_credentials token requests the BFF has made.</summary>
    public int ClientCredentialsCallCount => Volatile.Read(ref _clientCredentialsCallCount);

    /// <summary>The form of the most recent client_credentials token request.</summary>
    public IReadOnlyDictionary<string, string>? LastClientCredentialsForm { get; private set; }

    /// <summary>Delay before answering a client_credentials request, to widen race windows.</summary>
    public TimeSpan ClientCredentialsDelay { get; set; } = TimeSpan.Zero;

    /// <summary>When set, every client_credentials request returns this response instead of a token.</summary>
    public Func<HttpResponseMessage>? ClientCredentialsFailure { get; set; }

    public int ClientCredentialsLifetimeSeconds { get; set; } = 600;

    public InProcessOidcHandler()
    {
        _signingKey = new RsaSecurityKey(_rsa) { KeyId = "test-idp-key-1" };
        _signingCredentials = new SigningCredentials(_signingKey, SecurityAlgorithms.RsaSha256);
    }

    public string IssueCodeForAuthorizeRedirect(
        Uri authorizeUri,
        string subject = "user-42",
        string name = "Commander Nova",
        string email = "nova@heroops.local",
        string sid = "idp-sid-1",
        string? overrideChallenge = null)
    {
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(authorizeUri.Query);
        var challenge = overrideChallenge ?? query["code_challenge"].ToString();
        var nonce = query["nonce"].ToString();
        var redirectUri = query["redirect_uri"].ToString();
        var code = $"code_{Guid.NewGuid():N}";

        _codes[code] = new IssuedCode(challenge, nonce, redirectUri, subject, name, email, sid);
        return code;
    }

    public string CreateBackchannelLogoutToken(
        string? subject,
        string? sid,
        bool includeForbiddenNonce = false,
        string? typ = "logout+jwt")
    {
        var now = DateTime.UtcNow;
        var claims = new List<Claim>
        {
            new("jti", Guid.NewGuid().ToString("N")),
        };

        if (!string.IsNullOrEmpty(subject))
        {
            claims.Add(new Claim("sub", subject));
        }

        if (!string.IsNullOrEmpty(sid))
        {
            claims.Add(new Claim("sid", sid));
        }

        if (includeForbiddenNonce)
        {
            claims.Add(new Claim("nonce", "forbidden-nonce"));
        }

        var payload = new JwtPayload(Issuer, ClientId, claims, now, now.AddMinutes(5), now);
        payload["events"] = new Dictionary<string, object>
        {
            ["http://schemas.openid.net/event/backchannel-logout"] = new Dictionary<string, object>(),
        };

        var header = new JwtHeader(_signingCredentials);
        if (typ is null)
        {
            header.Remove("typ");
        }
        else
        {
            header["typ"] = typ;
        }

        var token = new JwtSecurityToken(header, payload);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;

        if (request.Method == HttpMethod.Get && path == "/.well-known/openid-configuration")
        {
            return JsonResponse(HttpStatusCode.OK, new
            {
                issuer = Issuer,
                authorization_endpoint = $"{Issuer}/authorize",
                token_endpoint = $"{Issuer}/token",
                jwks_uri = $"{Issuer}/jwks",
                end_session_endpoint = $"{Issuer}/endsession",
                revocation_endpoint = $"{Issuer}/revoke",
            });
        }

        if (request.Method == HttpMethod.Get && path == "/jwks")
        {
            var pub = _rsa.ExportParameters(includePrivateParameters: false);
            var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(pub) { KeyId = _signingKey.KeyId });
            return JsonResponse(HttpStatusCode.OK, new
            {
                keys = new[]
                {
                    new { kty = jwk.Kty, kid = jwk.Kid, use = "sig", alg = "RS256", n = jwk.N, e = jwk.E },
                },
            });
        }

        if (request.Method == HttpMethod.Post && path == "/token")
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(body);
            var grantType = form["grant_type"].ToString();

            if (grantType == "authorization_code")
            {
                return HandleAuthorizationCodeGrant(form);
            }

            if (grantType == "refresh_token")
            {
                return await HandleRefreshTokenGrantAsync(form, cancellationToken);
            }

            if (grantType == "client_credentials")
            {
                Interlocked.Increment(ref _clientCredentialsCallCount);
                LastClientCredentialsForm = form.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal);
                if (ClientCredentialsDelay > TimeSpan.Zero)
                {
                    await Task.Delay(ClientCredentialsDelay, cancellationToken);
                }

                if (ClientCredentialsFailure is { } ccFailure)
                {
                    return ccFailure();
                }

                if (form["client_id"].ToString() != ClientId || form["client_secret"].ToString() != ClientSecret)
                {
                    return JsonResponse(HttpStatusCode.Unauthorized, new { error = "invalid_client" });
                }

                var seq = Interlocked.Increment(ref _tokenSequence);
                return JsonResponse(HttpStatusCode.OK, new
                {
                    access_token = $"app_token_{seq}",
                    expires_in = ClientCredentialsLifetimeSeconds,
                    token_type = "Bearer",
                });
            }

            return JsonResponse(HttpStatusCode.BadRequest, new { error = "unsupported_grant_type" });
        }

        if (request.Method == HttpMethod.Post && path == "/revoke")
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(body);
            var token = form["token"].ToString();
            if (!string.IsNullOrEmpty(token))
            {
                _revokedTokens.Add(token);
                _refreshTokens.TryRemove(token, out _);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage HandleAuthorizationCodeGrant(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> form)
    {
        var code = form["code"].ToString();
        var verifier = form["code_verifier"].ToString();
        var redirectUri = form["redirect_uri"].ToString();

        if (!_codes.TryRemove(code, out var issued))
        {
            return JsonResponse(HttpStatusCode.BadRequest, new { error = "invalid_grant" });
        }

        if (!string.Equals(redirectUri, issued.RedirectUri, StringComparison.Ordinal))
        {
            return JsonResponse(HttpStatusCode.BadRequest, new { error = "invalid_grant" });
        }

        // Enforce real RFC 7636 S256 PKCE verification.
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.ASCII.GetBytes(verifier), hash);
        var computedChallenge = BffCookieService.Base64UrlEncode(hash);
        if (!BffCookieService.ConstantTimeEquals(computedChallenge, issued.CodeChallenge))
        {
            return JsonResponse(HttpStatusCode.BadRequest, new { error = "invalid_grant", error_description = "PKCE mismatch" });
        }

        var seq = Interlocked.Increment(ref _tokenSequence);
        var accessToken = MintAccessToken(issued.Subject, issued.Sid, tenantId: "tenant-alpha", seq: seq, prefix: "user_access_token");
        var refreshToken = $"user_refresh_token_{seq}_{Guid.NewGuid():N}";
        var idToken = MintIdToken(issued.Subject, issued.Name, issued.Email, issued.Sid, issued.Nonce);

        _refreshTokens[refreshToken] = new RefreshRecord(issued.Subject, issued.Sid, Used: false);

        return JsonResponse(HttpStatusCode.OK, new
        {
            access_token = accessToken,
            refresh_token = refreshToken,
            id_token = idToken,
            expires_in = AccessTokenLifetimeSeconds,
            token_type = "Bearer",
        });
    }

    private async Task<HttpResponseMessage> HandleRefreshTokenGrantAsync(
        Dictionary<string, Microsoft.Extensions.Primitives.StringValues> form,
        CancellationToken ct)
    {
        Interlocked.Increment(ref _refreshCallCount);
        if (RefreshDelay > TimeSpan.Zero)
        {
            await Task.Delay(RefreshDelay, ct);
        }

        if (FailNextRefresh)
        {
            return JsonResponse(HttpStatusCode.BadRequest, new { error = "invalid_grant" });
        }

        if (RefreshFailure is { } failure)
        {
            return failure();
        }

        var incoming = form["refresh_token"].ToString();
        if (!_refreshTokens.TryGetValue(incoming, out var record))
        {
            return JsonResponse(HttpStatusCode.BadRequest, new { error = "invalid_grant" });
        }

        // Enforce strict Refresh Token Rotation reuse detection.
        if (record.Used || !_refreshTokens.TryUpdate(incoming, record with { Used = true }, record))
        {
            return JsonResponse(HttpStatusCode.BadRequest, new { error = "invalid_grant", error_description = "refresh_token_reused" });
        }

        var seq = Interlocked.Increment(ref _tokenSequence);
        var newAccessToken = MintAccessToken(record.Subject, record.Sid, tenantId: "tenant-alpha", seq: seq, prefix: "refreshed_access_token");
        var newRefreshToken = $"rotated_refresh_token_{seq}_{Guid.NewGuid():N}";
        _refreshTokens[newRefreshToken] = new RefreshRecord(record.Subject, record.Sid, Used: false);

        return JsonResponse(HttpStatusCode.OK, new
        {
            access_token = newAccessToken,
            refresh_token = newRefreshToken,
            expires_in = AccessTokenLifetimeSeconds,
            token_type = "Bearer",
        });
    }

    public TokenValidationParameters CreateAccessTokenValidationParameters() => new()
    {
        ValidIssuer = Issuer,
        ValidAudience = "angular-jig-downstream-api",
        IssuerSigningKey = _signingKey,
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateIssuerSigningKey = true,
        ValidateLifetime = true,
    };

    private string MintAccessToken(string subject, string sid, string tenantId, int seq, string prefix)
    {
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: "angular-jig-downstream-api",
            claims:
            [
                new Claim("sub", subject),
                new Claim("sid", sid),
                new Claim("tenant_id", tenantId),
                new Claim("role", "commander"),
                new Claim("scope", "assets.read ops.read"),
                new Claim("jti", $"{prefix}_{seq}_{Guid.NewGuid():N}"),
            ],
            notBefore: now,
            expires: now.AddSeconds(AccessTokenLifetimeSeconds),
            signingCredentials: _signingCredentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private string MintIdToken(string subject, string name, string email, string sid, string nonce)
    {
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: ClientId,
            claims:
            [
                new Claim("sub", subject),
                new Claim("name", name),
                new Claim("email", email),
                new Claim("sid", sid),
                new Claim("nonce", nonce),
                new Claim("role", "commander"),
            ],
            notBefore: now,
            expires: now.AddMinutes(10),
            signingCredentials: _signingCredentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object payload) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _rsa.Dispose();
        }

        base.Dispose(disposing);
    }

    private sealed record IssuedCode(
        string CodeChallenge,
        string Nonce,
        string RedirectUri,
        string Subject,
        string Name,
        string Email,
        string Sid);

    private sealed record RefreshRecord(string Subject, string Sid, bool Used);
}
