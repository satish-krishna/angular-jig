using Microsoft.Extensions.Options;
using StrictBff.AspNetCore.Configuration;

namespace StrictBff.AspNetCore.Oidc;

/// <summary>
/// Supplies the token guest calls carry downstream: the BFF's own client-credentials access token
/// (ADR-0004). Guests belong to the BFF, so every guest shares this one token; downstream APIs see
/// one application and never learn which guest is behind a call.
/// The token is cached until shortly before it expires, and concurrent callers share one fetch.
/// </summary>
public sealed class GuestAppTokenProvider(
    OidcClientService oidc,
    IOptions<BffOptions> options,
    TimeProvider timeProvider) : IDisposable
{
    private readonly SemaphoreSlim _fetchLock = new(1, 1);
    private AppToken? _cached;

    /// <summary>Returns the app token, or null when the identity provider would not issue one.</summary>
    public async Task<string?> GetAccessTokenAsync(CancellationToken ct)
    {
        if (TryGetFresh(out var token))
        {
            return token;
        }

        await _fetchLock.WaitAsync(ct);
        try
        {
            // Another caller may have fetched it while this one waited.
            if (TryGetFresh(out token))
            {
                return token;
            }

            var fetched = await oidc.RequestClientCredentialsTokenAsync(options.Value.Guest.DownstreamScopes, ct);
            if (fetched is null)
            {
                return null;
            }

            Volatile.Write(ref _cached, fetched);
            return fetched.AccessToken;
        }
        finally
        {
            _fetchLock.Release();
        }
    }

    private bool TryGetFresh(out string? token)
    {
        var cached = Volatile.Read(ref _cached);
        if (cached is not null && timeProvider.GetUtcNow() < cached.ExpiresAt - options.Value.RefreshSkew)
        {
            token = cached.AccessToken;
            return true;
        }

        token = null;
        return false;
    }

    public void Dispose() => _fetchLock.Dispose();
}

public sealed record AppToken(string AccessToken, DateTimeOffset ExpiresAt);
