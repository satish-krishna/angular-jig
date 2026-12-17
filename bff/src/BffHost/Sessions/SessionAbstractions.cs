namespace BffHost.Sessions;

public interface ISessionStore
{
    Task<BffSession?> GetAsync(string sessionId, CancellationToken ct);
    Task SetAsync(BffSession session, CancellationToken ct);
    Task DeleteAsync(string sessionId, CancellationToken ct);
    Task IndexIdpSessionAsync(string subject, string? sid, string sessionId, CancellationToken ct);
    Task<IReadOnlyList<string>> FindByIdpSessionAsync(string subject, string? sid, CancellationToken ct);
}

public interface IAuthTransactionStore
{
    Task SaveAsync(string state, AuthTransaction transaction, TimeSpan ttl, CancellationToken ct);
    Task<AuthTransaction?> ConsumeAsync(string state, CancellationToken ct);
}

public interface ISessionRefreshLock
{
    Task<IAsyncDisposable> AcquireAsync(string sessionId, CancellationToken ct);
}

public interface ITokenProtector
{
    string Protect(TokenSet tokens);
    TokenSet Unprotect(string protectedPayload);
}

public interface IGuestUpgradeHandler
{
    Task OnUpgradeAsync(BffSession guestSession, BffSession authenticatedSession, CancellationToken ct);
}

public interface IGuestDownstreamAuthStrategy
{
    Task ApplyAsync(BffSession guestSession, HttpRequestMessage upstreamRequest, CancellationToken ct);
}
