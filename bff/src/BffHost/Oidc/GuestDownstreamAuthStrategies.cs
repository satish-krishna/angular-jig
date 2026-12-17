using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using BffHost.Configuration;
using BffHost.Sessions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace BffHost.Oidc;

public sealed class GuestJwtSigningKeyProvider : IDisposable
{
    private readonly RSA _rsa;

    public RsaSecurityKey SigningKey { get; }
    public SigningCredentials SigningCredentials { get; }

    public GuestJwtSigningKeyProvider()
    {
        _rsa = RSA.Create(2048);
        SigningKey = new RsaSecurityKey(_rsa) { KeyId = "bff-guest-key-1" };
        SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.RsaSha256);
    }

    public JsonWebKey ExportPublicJwk()
    {
        var pubParams = _rsa.ExportParameters(includePrivateParameters: false);
        var pubKey = new RsaSecurityKey(pubParams) { KeyId = SigningKey.KeyId };
        return JsonWebKeyConverter.ConvertFromRSASecurityKey(pubKey);
    }

    public void Dispose() => _rsa.Dispose();
}

public sealed class ConfiguredGuestDownstreamAuthStrategy(
    IOptions<BffOptions> options,
    GuestJwtSigningKeyProvider keyProvider,
    OidcClientService oidcClient,
    TimeProvider timeProvider) : IGuestDownstreamAuthStrategy
{
    private readonly BffOptions _options = options.Value;

    public async Task ApplyAsync(BffSession guestSession, HttpRequestMessage upstreamRequest, CancellationToken ct)
    {
        var guestId = guestSession.GuestId
            ?? throw new InvalidOperationException("Guest session missing GuestId.");

        upstreamRequest.Headers.Remove("X-Bff-Session-Kind");
        upstreamRequest.Headers.TryAddWithoutValidation("X-Bff-Session-Kind", "guest");

        switch (_options.Guest.DownstreamAuth)
        {
            case GuestDownstreamAuthMode.SignedGuestJwt:
                var jwt = MintGuestJwt(guestId, guestSession.PublicSessionId);
                upstreamRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                upstreamRequest.Headers.TryAddWithoutValidation("X-Bff-Guest-Id", guestId);
                break;

            case GuestDownstreamAuthMode.ClientCredentialsWithGuestHeader:
                var appToken = await oidcClient.AcquireClientCredentialsTokenAsync(
                    _options.Guest.ClientCredentialsScope,
                    ct);
                upstreamRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", appToken);
                upstreamRequest.Headers.TryAddWithoutValidation("X-Bff-Guest-Id", guestId);
                break;

            case GuestDownstreamAuthMode.TrustedHeadersOnly:
                upstreamRequest.Headers.Authorization = null;
                upstreamRequest.Headers.TryAddWithoutValidation("X-Bff-Guest-Id", guestId);
                break;

            default:
                throw new InvalidOperationException($"Unsupported guest downstream auth mode '{_options.Guest.DownstreamAuth}'.");
        }
    }

    private string MintGuestJwt(string guestId, string publicSessionId)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var token = new JwtSecurityToken(
            issuer: _options.Guest.GuestJwtIssuer,
            audience: _options.Guest.GuestJwtAudience,
            claims:
            [
                new Claim("sub", guestId),
                new Claim("actor_type", "guest"),
                new Claim("psid", publicSessionId),
            ],
            notBefore: now,
            expires: now.Add(_options.Guest.GuestJwtLifetime),
            signingCredentials: keyProvider.SigningCredentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
