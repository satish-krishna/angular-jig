using StrictBff.AspNetCore.Configuration;

namespace StrictBff.AspNetCore.Sessions;

public interface ISessionStore
{
    Task<BffSession?> GetAsync(string sessionKeyHash, CancellationToken ct);
    Task SetAsync(BffSession session, CancellationToken ct);
    Task<bool> TryCreateGuestWithinCapAsync(BffSession session, int maxLiveGuestSessions, CancellationToken ct);
    Task DeleteAsync(string sessionKeyHash, CancellationToken ct);
    Task IndexIdpSessionAsync(string subject, string? sid, string sessionKeyHash, CancellationToken ct);
    Task<IReadOnlyList<string>> FindByIdpSessionAsync(string? subject, string? sid, CancellationToken ct);

    Task<BffSession?> TryExtendSlidingAsync(
        string sessionKeyHash,
        DateTimeOffset now,
        DateTimeOffset newSlidingExpiresAt,
        CancellationToken ct);

    Task<BffSession?> TryMarkGuestWrittenAsync(
        string sessionKeyHash,
        DateTimeOffset now,
        TimeSpan guestWrittenSlidingExpiration,
        CancellationToken ct);

    Task<BffSession?> TryUpdateTokensAsync(
        string sessionKeyHash,
        string encryptedTokens,
        DateTimeOffset now,
        CancellationToken ct);

    Task<SessionItemWriteResult> TrySetItemAsync(
        string sessionKeyHash,
        SessionItemNamespace itemNamespace,
        string key,
        string value,
        SessionItemWriteMode mode,
        int maxKeysPerSession,
        TimeSpan guestWrittenSlidingExpiration,
        DateTimeOffset now,
        CancellationToken ct);

    Task<SessionItemDeleteResult> TryRemoveItemAsync(
        string sessionKeyHash,
        SessionItemNamespace itemNamespace,
        string key,
        DateTimeOffset now,
        CancellationToken ct);
}

public interface ISessionDataService
{
    Task<SessionItemWriteResult> SetServerItemAsync(
        HttpContext context,
        string key,
        string value,
        SessionItemWriteMode? mode = null,
        CancellationToken ct = default);

    Task<SessionItemEntry?> GetServerItemAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default);

    Task<string?> GetServerValueAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, SessionItemEntry>?> GetAllServerItemsAsync(
        HttpContext context,
        CancellationToken ct = default);

    Task<SessionItemDeleteResult> RemoveServerItemAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default);

    Task<SessionItemWriteResult> SetClientItemAsync(
        HttpContext context,
        string key,
        string value,
        CancellationToken ct = default);

    Task<SessionItemEntry?> GetClientItemAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, SessionItemEntry>?> GetAllClientItemsAsync(
        HttpContext context,
        CancellationToken ct = default);

    Task<SessionItemDeleteResult> RemoveClientItemAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default);
}

public interface IAuthTransactionStore
{
    Task<bool> TrySaveWithinCapAsync(
        string state,
        AuthTransaction transaction,
        string clientPartitionKey,
        TimeSpan ttl,
        int maxPendingTransactions,
        int maxPendingPerClient,
        CancellationToken ct);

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

/// <summary>
/// Runs when a guest signs in, before the new authenticated session is stored. Guest data lives in
/// the guest's BFF session (ADR-0004), so this is the one place it can move to the user's account:
/// copy it into the returned session, or send it to a downstream API with the user's token.
/// Handlers run in registration order, each receiving the session the previous one returned.
/// </summary>
public interface IGuestUpgradeHandler
{
    Task<BffSession> OnUpgradeAsync(BffSession guestSession, BffSession authenticatedSession, CancellationToken ct);
}
