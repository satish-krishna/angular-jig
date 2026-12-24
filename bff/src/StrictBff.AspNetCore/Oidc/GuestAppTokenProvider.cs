using Microsoft.Extensions.Options;
using StrictBff.AspNetCore.Configuration;

namespace StrictBff.AspNetCore.Oidc;

/// <summary>
/// Supplies the token guest calls carry downstream: the BFF's own client-credentials access token
/// (ADR-0004). Guests belong to the BFF, so every guest shares this one token; downstream APIs see
/// one application and never learn which guest is behind a call.
/// The token is cached until shortly before it expires, and concurrent callers share one fetch.
/// A failed fetch is remembered for <see cref="FailureBackoff"/>, the Retry-After the caller sends,
/// so guests queued behind a slow failure get 503 at once instead of each calling the IdP again.
/// </summary>
public sealed class GuestAppTokenProvider(
    OidcClientService oidc,
    IOptions<BffOptions> options,
    TimeProvider timeProvider) : IDisposable
{
    public static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _fetchLock = new(1, 1);
    private AppToken? _cached;
    private long _failedUntilTicks;

    /// <summary>Returns the app token, or null when the identity provider would not issue one.</summary>
    public async Task<string?> GetAccessTokenAsync(CancellationToken ct)
    {
        if (TryGetFresh(out var token))
        {
            return token;
        }

        if (InFailureBackoff())
        {
            return null;
        }

        await _fetchLock.WaitAsync(ct);
        try
        {
            // Another caller may have fetched it, or failed to, while this one waited.
            if (TryGetFresh(out token))
            {
                return token;
            }

            if (InFailureBackoff())
            {
                return null;
            }

            var fetched = await oidc.RequestClientCredentialsTokenAsync(options.Value.Guest.DownstreamScopes, ct);
            if (fetched is null)
            {
                Interlocked.Exchange(ref _failedUntilTicks, (timeProvider.GetUtcNow() + FailureBackoff).UtcTicks);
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

    private bool InFailureBackoff() =>
        timeProvider.GetUtcNow().UtcTicks < Interlocked.Read(ref _failedUntilTicks);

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
