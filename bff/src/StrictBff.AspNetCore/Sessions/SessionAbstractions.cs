using StrictBff.AspNetCore.Configuration;

namespace StrictBff.AspNetCore.Sessions;

public interface ISessionStore
{
    Task<BffSession?> GetAsync(string sessionKeyHash, CancellationToken ct);
    Task SetAsync(BffSession session, CancellationToken ct);
    Task<bool> TryCreateGuestWithinCapAsync(BffSession session, int maxLiveGuestSessions, CancellationToken ct);
    Task DeleteAsync(string sessionKeyHash, CancellationToken ct);
    Task IndexIdpSessionAsync(string subject, string? sid, string sessionKeyHash, CancellationToken ct);
    Task<IReadOnlyList<string>> FindByIdpSessionAsync(string subject, string? sid, CancellationToken ct);

    Task<SessionItemWriteResult> TrySetItemAsync(
        string sessionKeyHash,
        string key,
        string value,
        SessionItemWriteMode mode,
        int maxKeysPerSession,
        TimeSpan guestWrittenSlidingExpiration,
        DateTimeOffset now,
        CancellationToken ct);

    Task<SessionItemDeleteResult> TryRemoveItemAsync(
        string sessionKeyHash,
        string key,
        DateTimeOffset now,
        CancellationToken ct);
}

public interface ISessionDataService
{
    Task<SessionItemWriteResult> SetAsync(
        HttpContext context,
        string key,
        string value,
        SessionItemWriteMode? mode = null,
        CancellationToken ct = default);

    Task<SessionItemEntry?> GetAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default);

    Task<string?> GetValueAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, SessionItemEntry>?> GetAllAsync(
        HttpContext context,
        CancellationToken ct = default);

    Task<SessionItemDeleteResult> RemoveAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default);
}

public interface IAuthTransactionStore
{
    Task<bool> TrySaveWithinCapAsync(string state, AuthTransaction transaction, TimeSpan ttl, int maxPendingTransactions, CancellationToken ct);
    Task<AuthTransaction?> ConsumeAsync(string state, CancellationToken ct);
}

public interface ISessionRefreshLock
{
    Task<IAsyncDisposable> AcquireAsync(string sessionKeyHash, CancellationToken ct);
}

public interface ITokenProtector
{
    string Protect(string sessionKeyHash, TokenSet tokens);
    TokenSet Unprotect(string sessionKeyHash, string protectedPayload);
}

public interface IJtiReplayCache
{
    Task<bool> TryRecordAsync(string jti, DateTimeOffset expiresAt, CancellationToken ct);
}

public interface IGuestUpgradeHandler
{
    Task OnUpgradeAsync(BffSession guestSession, BffSession authenticatedSession, CancellationToken ct);
}

public interface IGuestDownstreamAuthStrategy
{
    Task ApplyAsync(BffSession guestSession, HttpRequestMessage upstreamRequest, CancellationToken ct);
}
