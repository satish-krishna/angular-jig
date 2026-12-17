using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using StrictBff.AspNetCore.Configuration;

namespace StrictBff.AspNetCore.Sessions;

public sealed class InMemorySessionStore(TimeProvider timeProvider) : ISessionStore
{
    private readonly ConcurrentDictionary<string, BffSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _idpIndex = new(StringComparer.Ordinal);
    private readonly object _guestCapGate = new();
    private readonly object _itemGate = new();

    public Task<BffSession?> GetAsync(string sessionKeyHash, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(sessionKeyHash, out var session))
        {
            return Task.FromResult<BffSession?>(null);
        }

        var now = timeProvider.GetUtcNow();
        if (IsExpired(session, now))
        {
            _sessions.TryRemove(sessionKeyHash, out _);
            return Task.FromResult<BffSession?>(null);
        }

        return Task.FromResult<BffSession?>(session);
    }

    public Task SetAsync(BffSession session, CancellationToken ct)
    {
        _sessions[session.SessionKeyHash] = session;
        return Task.CompletedTask;
    }

    public Task<bool> TryCreateGuestWithinCapAsync(BffSession session, int maxLiveGuestSessions, CancellationToken ct)
    {
        lock (_guestCapGate)
        {
            var now = timeProvider.GetUtcNow();
            var liveGuests = 0;

            foreach (var kv in _sessions)
            {
                if (IsExpired(kv.Value, now))
                {
                    _sessions.TryRemove(kv.Key, out _);
                    continue;
                }

                if (kv.Value.Kind == SessionKind.Guest)
                {
                    liveGuests++;
                }
            }

            if (liveGuests >= maxLiveGuestSessions)
            {
                return Task.FromResult(false);
            }

            _sessions[session.SessionKeyHash] = session;
            return Task.FromResult(true);
        }
    }

    public Task DeleteAsync(string sessionKeyHash, CancellationToken ct)
    {
        if (_sessions.TryRemove(sessionKeyHash, out var removed) && removed.User is not null)
        {
            RemoveFromIndex(SubjectKey(removed.User.Subject), sessionKeyHash);
            if (!string.IsNullOrEmpty(removed.IdpSessionId))
            {
                RemoveFromIndex(SubjectSidKey(removed.User.Subject, removed.IdpSessionId), sessionKeyHash);
            }
        }

        return Task.CompletedTask;
    }

    public Task IndexIdpSessionAsync(string subject, string? sid, string sessionKeyHash, CancellationToken ct)
    {
        AddToIndex(SubjectKey(subject), sessionKeyHash);
        if (!string.IsNullOrEmpty(sid))
        {
            AddToIndex(SubjectSidKey(subject, sid), sessionKeyHash);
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

    public Task<SessionItemWriteResult> TrySetItemAsync(
        string sessionKeyHash,
        string key,
        string value,
        SessionItemWriteMode mode,
        int maxKeysPerSession,
        TimeSpan guestWrittenSlidingExpiration,
        DateTimeOffset now,
        CancellationToken ct)
    {
        lock (_itemGate)
        {
            if (!_sessions.TryGetValue(sessionKeyHash, out var session))
            {
                return Task.FromResult(new SessionItemWriteResult(SessionItemWriteStatus.SessionNotFound, null, "session_required"));
            }

            if (IsExpired(session, now))
            {
                _sessions.TryRemove(sessionKeyHash, out _);
                return Task.FromResult(new SessionItemWriteResult(SessionItemWriteStatus.SessionNotFound, null, "session_required"));
            }

            var existingItems = session.SafeItems;
            if (existingItems.TryGetValue(key, out var existing))
            {
                if (existing.Mode == SessionItemWriteMode.WriteOnce)
                {
                    return Task.FromResult(new SessionItemWriteResult(
                        SessionItemWriteStatus.AlreadySet,
                        existing,
                        "session_item_write_once"));
                }

                var updatedDict = new Dictionary<string, SessionItemEntry>(existingItems, StringComparer.Ordinal);
                var updatedEntry = existing with
                {
                    Value = value,
                    Mode = mode,
                    UpdatedAt = now,
                };
                updatedDict[key] = updatedEntry;

                _sessions[sessionKeyHash] = ApplyItemWriteToSession(session, updatedDict, guestWrittenSlidingExpiration, now);
                return Task.FromResult(new SessionItemWriteResult(SessionItemWriteStatus.Updated, updatedEntry));
            }

            if (existingItems.Count >= maxKeysPerSession)
            {
                return Task.FromResult(new SessionItemWriteResult(
                    SessionItemWriteStatus.CapacityReached,
                    null,
                    "session_item_capacity_reached"));
            }

            var nextDict = new Dictionary<string, SessionItemEntry>(existingItems, StringComparer.Ordinal);
            var createdEntry = new SessionItemEntry(value, mode, now, now);
            nextDict[key] = createdEntry;

            _sessions[sessionKeyHash] = ApplyItemWriteToSession(session, nextDict, guestWrittenSlidingExpiration, now);
            return Task.FromResult(new SessionItemWriteResult(SessionItemWriteStatus.Created, createdEntry));
        }
    }

    public Task<SessionItemDeleteResult> TryRemoveItemAsync(
        string sessionKeyHash,
        string key,
        DateTimeOffset now,
        CancellationToken ct)
    {
        lock (_itemGate)
        {
            if (!_sessions.TryGetValue(sessionKeyHash, out var session))
            {
                return Task.FromResult(new SessionItemDeleteResult(SessionItemDeleteStatus.SessionNotFound, "session_required"));
            }

            if (IsExpired(session, now))
            {
                _sessions.TryRemove(sessionKeyHash, out _);
                return Task.FromResult(new SessionItemDeleteResult(SessionItemDeleteStatus.SessionNotFound, "session_required"));
            }

            var existingItems = session.SafeItems;
            if (!existingItems.TryGetValue(key, out var existing))
            {
                return Task.FromResult(new SessionItemDeleteResult(SessionItemDeleteStatus.NotFound, "session_item_not_found"));
            }

            if (existing.Mode == SessionItemWriteMode.WriteOnce)
            {
                return Task.FromResult(new SessionItemDeleteResult(SessionItemDeleteStatus.ImmutableWriteOnce, "session_item_write_once"));
            }

            var nextDict = new Dictionary<string, SessionItemEntry>(existingItems, StringComparer.Ordinal);
            nextDict.Remove(key);

            _sessions[sessionKeyHash] = session with
            {
                Items = nextDict,
                LastAccessedAt = now,
            };

            return Task.FromResult(new SessionItemDeleteResult(SessionItemDeleteStatus.Deleted));
        }
    }

    private static BffSession ApplyItemWriteToSession(
        BffSession session,
        IReadOnlyDictionary<string, SessionItemEntry> items,
        TimeSpan guestWrittenSlidingExpiration,
        DateTimeOffset now)
    {
        if (session.Kind == SessionKind.Guest && !session.HasWritten)
        {
            var extendedSliding = now.Add(guestWrittenSlidingExpiration);
            if (extendedSliding > session.AbsoluteExpiresAt)
            {
                extendedSliding = session.AbsoluteExpiresAt;
            }

            return session with
            {
                Items = items,
                HasWritten = true,
                LastAccessedAt = now,
                SlidingExpiresAt = extendedSliding,
            };
        }

        return session with
        {
            Items = items,
            LastAccessedAt = now,
        };
    }

    private static bool IsExpired(BffSession session, DateTimeOffset now) =>
        now >= session.SlidingExpiresAt || now >= session.AbsoluteExpiresAt;

    private void AddToIndex(string key, string sessionKeyHash)
    {
        var set = _idpIndex.GetOrAdd(key, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        set[sessionKeyHash] = 0;
    }

    private void RemoveFromIndex(string key, string sessionKeyHash)
    {
        if (_idpIndex.TryGetValue(key, out var set))
        {
            set.TryRemove(sessionKeyHash, out _);
        }
    }

    private static string SubjectKey(string subject) => $"sub:{subject}";
    private static string SubjectSidKey(string subject, string sid) => $"sub:{subject}:sid:{sid}";
}

public sealed class InMemoryAuthTransactionStore(TimeProvider timeProvider) : IAuthTransactionStore
{
    private readonly ConcurrentDictionary<string, (AuthTransaction Tx, DateTimeOffset ExpiresAt)> _store = new(StringComparer.Ordinal);
    private readonly object _capGate = new();

    public Task<bool> TrySaveWithinCapAsync(
        string state,
        AuthTransaction transaction,
        TimeSpan ttl,
        int maxPendingTransactions,
        CancellationToken ct)
    {
        lock (_capGate)
        {
            var now = timeProvider.GetUtcNow();
            var live = 0;
            foreach (var kv in _store)
            {
                if (now >= kv.Value.ExpiresAt)
                {
                    _store.TryRemove(kv.Key, out _);
                }
                else
                {
                    live++;
                }
            }

            if (live >= maxPendingTransactions)
            {
                return Task.FromResult(false);
            }

            _store[state] = (transaction, now.Add(ttl));
            return Task.FromResult(true);
        }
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

public sealed class InMemoryJtiReplayCache(TimeProvider timeProvider) : IJtiReplayCache
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private int _ops;

    public Task<bool> TryRecordAsync(string jti, DateTimeOffset expiresAt, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        if (Interlocked.Increment(ref _ops) % 128 == 0)
        {
            foreach (var kv in _seen)
            {
                if (now >= kv.Value)
                {
                    _seen.TryRemove(kv.Key, out _);
                }
            }
        }

        if (_seen.TryGetValue(jti, out var existingExpiry) && now < existingExpiry)
        {
            return Task.FromResult(false);
        }

        _seen[jti] = expiresAt;
        return Task.FromResult(true);
    }
}

public sealed class KeyedSemaphoreSessionRefreshLock : ISessionRefreshLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IAsyncDisposable> AcquireAsync(string sessionKeyHash, CancellationToken ct)
    {
        var semaphore = _locks.GetOrAdd(sessionKeyHash, _ => new SemaphoreSlim(1, 1));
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
    private const string PurposePrefix = "Bff.SessionTokens.v1";

    public string Protect(string sessionKeyHash, TokenSet tokens)
    {
        var protector = provider.CreateProtector($"{PurposePrefix}:{sessionKeyHash}");
        var json = JsonSerializer.Serialize(tokens);
        return protector.Protect(json);
    }

    public TokenSet Unprotect(string sessionKeyHash, string protectedPayload)
    {
        var protector = provider.CreateProtector($"{PurposePrefix}:{sessionKeyHash}");
        var json = protector.Unprotect(protectedPayload);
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
