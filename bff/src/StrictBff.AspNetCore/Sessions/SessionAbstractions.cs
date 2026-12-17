namespace StrictBff.AspNetCore.Sessions;

public interface ISessionStore
{
    Task<BffSession?> GetAsync(string sessionKeyHash, CancellationToken ct);
    Task SetAsync(BffSession session, CancellationToken ct);
    Task<bool> TryCreateGuestWithinCapAsync(BffSession session, int maxLiveGuestSessions, CancellationToken ct);
    Task DeleteAsync(string sessionKeyHash, CancellationToken ct);
    Task IndexIdpSessionAsync(string subject, string? sid, string sessionKeyHash, CancellationToken ct);
    Task<IReadOnlyList<string>> FindByIdpSessionAsync(string subject, string? sid, CancellationToken ct);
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
