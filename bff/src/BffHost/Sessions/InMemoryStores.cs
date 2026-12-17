using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace BffHost.Sessions;

public sealed class InMemorySessionStore(TimeProvider timeProvider) : ISessionStore
{
    private readonly ConcurrentDictionary<string, BffSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _idpIndex = new(StringComparer.Ordinal);

    public Task<BffSession?> GetAsync(string sessionId, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return Task.FromResult<BffSession?>(null);
        }

        var now = timeProvider.GetUtcNow();
        if (now >= session.SlidingExpiresAt || now >= session.AbsoluteExpiresAt)
        {
            _sessions.TryRemove(sessionId, out _);
            return Task.FromResult<BffSession?>(null);
        }

        return Task.FromResult<BffSession?>(session);
    }

    public Task SetAsync(BffSession session, CancellationToken ct)
    {
        _sessions[session.SessionId] = session;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string sessionId, CancellationToken ct)
    {
        if (_sessions.TryRemove(sessionId, out var removed) && removed.User is not null)
        {
            RemoveFromIndex(SubjectKey(removed.User.Subject), sessionId);
            if (!string.IsNullOrEmpty(removed.IdpSessionId))
            {
                RemoveFromIndex(SubjectSidKey(removed.User.Subject, removed.IdpSessionId), sessionId);
            }
        }

        return Task.CompletedTask;
    }

    public Task IndexIdpSessionAsync(string subject, string? sid, string sessionId, CancellationToken ct)
    {
        AddToIndex(SubjectKey(subject), sessionId);
        if (!string.IsNullOrEmpty(sid))
        {
            AddToIndex(SubjectSidKey(subject, sid), sessionId);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> FindByIdpSessionAsync(string subject, string? sid, CancellationToken ct)
    {
        var key = !string.IsNullOrEmpty(sid) ? SubjectSidKey(subject, sid) : SubjectKey(subject);
        if (!_idpIndex.TryGetValue(key, out var set))
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        return Task.FromResult<IReadOnlyList<string>>(set.Keys.ToList());
    }

    private void AddToIndex(string key, string sessionId)
    {
        var set = _idpIndex.GetOrAdd(key, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        set[sessionId] = 0;
    }

    private void RemoveFromIndex(string key, string sessionId)
    {
        if (_idpIndex.TryGetValue(key, out var set))
        {
            set.TryRemove(sessionId, out _);
        }
    }

    private static string SubjectKey(string subject) => $"sub:{subject}";
    private static string SubjectSidKey(string subject, string sid) => $"sub:{subject}:sid:{sid}";
}

public sealed class InMemoryAuthTransactionStore(TimeProvider timeProvider) : IAuthTransactionStore
{
    private readonly ConcurrentDictionary<string, (AuthTransaction Tx, DateTimeOffset ExpiresAt)> _store = new(StringComparer.Ordinal);

    public Task SaveAsync(string state, AuthTransaction transaction, TimeSpan ttl, CancellationToken ct)
    {
        _store[state] = (transaction, timeProvider.GetUtcNow().Add(ttl));
        return Task.CompletedTask;
    }

    public Task<AuthTransaction?> ConsumeAsync(string state, CancellationToken ct)
    {
        if (!_store.TryRemove(state, out var entry))
        {
            return Task.FromResult<AuthTransaction?>(null);
        }

        if (timeProvider.GetUtcNow() >= entry.ExpiresAt)
        {
            return Task.FromResult<AuthTransaction?>(null);
        }

        return Task.FromResult<AuthTransaction?>(entry.Tx);
    }
}

public sealed class KeyedSemaphoreSessionRefreshLock : ISessionRefreshLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IAsyncDisposable> AcquireAsync(string sessionId, CancellationToken ct)
    {
        var semaphore = _locks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(ct);
        return new Releaser(semaphore);
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            semaphore.Release();
            return ValueTask.CompletedTask;
        }
    }
}

public sealed class DataProtectionTokenProtector(IDataProtectionProvider provider) : ITokenProtector
{
    private const string Purpose = "Bff.SessionTokens.v1";
    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public string Protect(TokenSet tokens)
    {
        var json = JsonSerializer.Serialize(tokens);
        return _protector.Protect(json);
    }

    public TokenSet Unprotect(string protectedPayload)
    {
        var json = _protector.Unprotect(protectedPayload);
        return JsonSerializer.Deserialize<TokenSet>(json)
            ?? throw new InvalidOperationException("Failed to deserialize protected token payload.");
    }
}

public sealed class DefaultGuestUpgradeHandler(ILogger<DefaultGuestUpgradeHandler> logger) : IGuestUpgradeHandler
{
    public Task OnUpgradeAsync(BffSession guestSession, BffSession authenticatedSession, CancellationToken ct)
    {
        logger.LogInformation(
            "Upgraded guest session {GuestId} into authenticated subject {Subject}",
            guestSession.GuestId,
            authenticatedSession.User?.Subject);
        return Task.CompletedTask;
    }
}
