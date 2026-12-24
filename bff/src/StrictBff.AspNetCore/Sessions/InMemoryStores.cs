using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using StrictBff.AspNetCore.Configuration;

namespace StrictBff.AspNetCore.Sessions;

public sealed class InMemorySessionStore(TimeProvider timeProvider) : ISessionStore
{
    private readonly Dictionary<string, BffSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _idpIndex = new(StringComparer.Ordinal);
    private readonly object _sessionGate = new();
    private int _liveGuestCount;

    public Task<BffSession?> GetAsync(string sessionKeyHash, CancellationToken ct)
    {
        lock (_sessionGate)
        {
            if (!_sessions.TryGetValue(sessionKeyHash, out var session))
            {
                return Task.FromResult<BffSession?>(null);
            }

            if (IsExpired(session, timeProvider.GetUtcNow()))
            {
                RemoveSessionLocked(sessionKeyHash, session);
                return Task.FromResult<BffSession?>(null);
            }

            return Task.FromResult<BffSession?>(session);
        }
    }

    public Task SetAsync(BffSession session, CancellationToken ct)
    {
        lock (_sessionGate)
        {
            var existed = _sessions.TryGetValue(session.SessionKeyHash, out var previous);
            if (existed && previous!.Kind == SessionKind.Guest)
            {
                _liveGuestCount = Math.Max(0, _liveGuestCount - 1);
            }

            _sessions[session.SessionKeyHash] = session with { Version = (previous?.Version ?? 0) + 1 };
            if (session.Kind == SessionKind.Guest)
            {
                _liveGuestCount++;
            }

            return Task.CompletedTask;
        }
    }

    public Task<bool> TryCreateGuestWithinCapAsync(BffSession session, int maxLiveGuestSessions, CancellationToken ct)
    {
        lock (_sessionGate)
        {
            if (_liveGuestCount >= maxLiveGuestSessions)
            {
                SweepExpiredLocked(timeProvider.GetUtcNow());
            }

            if (_liveGuestCount >= maxLiveGuestSessions)
            {
                return Task.FromResult(false);
            }

            if (_sessions.TryGetValue(session.SessionKeyHash, out var existing) && existing.Kind == SessionKind.Guest)
            {
                _liveGuestCount = Math.Max(0, _liveGuestCount - 1);
            }

            _sessions[session.SessionKeyHash] = session with { Version = 1 };
            _liveGuestCount++;
            return Task.FromResult(true);
        }
    }

    public Task DeleteAsync(string sessionKeyHash, CancellationToken ct)
    {
        lock (_sessionGate)
        {
            if (_sessions.TryGetValue(sessionKeyHash, out var removed))
            {
                RemoveSessionLocked(sessionKeyHash, removed);
            }

            return Task.CompletedTask;
        }
    }

    public Task IndexIdpSessionAsync(string subject, string? sid, string sessionKeyHash, CancellationToken ct)
    {
        lock (_sessionGate)
        {
            AddToIndexLocked(SubjectKey(subject), sessionKeyHash);
            if (!string.IsNullOrEmpty(sid))
            {
                AddToIndexLocked(SidOnlyKey(sid), sessionKeyHash);
                AddToIndexLocked(SubjectSidKey(subject, sid), sessionKeyHash);
            }

            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<string>> FindByIdpSessionAsync(string? subject, string? sid, CancellationToken ct)
    {
        lock (_sessionGate)
        {
            string? key = (!string.IsNullOrEmpty(subject), !string.IsNullOrEmpty(sid)) switch
            {
                (true, true) => SubjectSidKey(subject!, sid!),
                (false, true) => SidOnlyKey(sid!),
                (true, false) => SubjectKey(subject!),
                _ => null,
            };

            if (key is null || !_idpIndex.TryGetValue(key, out var set))
            {
                return Task.FromResult<IReadOnlyList<string>>([]);
            }

            return Task.FromResult<IReadOnlyList<string>>(set.ToList());
        }
    }

    public Task<BffSession?> TryExtendSlidingAsync(
        string sessionKeyHash,
        DateTimeOffset now,
        DateTimeOffset newSlidingExpiresAt,
        CancellationToken ct)
    {
        lock (_sessionGate)
        {
            if (!_sessions.TryGetValue(sessionKeyHash, out var session))
            {
                return Task.FromResult<BffSession?>(null);
            }

            if (IsExpired(session, now))
            {
                RemoveSessionLocked(sessionKeyHash, session);
                return Task.FromResult<BffSession?>(null);
            }

            var capped = newSlidingExpiresAt > session.AbsoluteExpiresAt
                ? session.AbsoluteExpiresAt
                : newSlidingExpiresAt;

            var updated = session with
            {
                LastAccessedAt = now,
                SlidingExpiresAt = capped > session.SlidingExpiresAt ? capped : session.SlidingExpiresAt,
                Version = session.Version + 1,
            };

            _sessions[sessionKeyHash] = updated;
            return Task.FromResult<BffSession?>(updated);
        }
    }

    public Task<BffSession?> TryMarkGuestWrittenAsync(
        string sessionKeyHash,
        DateTimeOffset now,
        TimeSpan guestWrittenSlidingExpiration,
        CancellationToken ct)
    {
        lock (_sessionGate)
        {
            if (!_sessions.TryGetValue(sessionKeyHash, out var session))
            {
                return Task.FromResult<BffSession?>(null);
            }

            if (IsExpired(session, now))
            {
                RemoveSessionLocked(sessionKeyHash, session);
                return Task.FromResult<BffSession?>(null);
            }

            if (session.Kind != SessionKind.Guest || session.HasWritten)
            {
                return Task.FromResult<BffSession?>(session);
            }

            var extended = now.Add(guestWrittenSlidingExpiration);
            if (extended > session.AbsoluteExpiresAt)
            {
                extended = session.AbsoluteExpiresAt;
            }

            var updated = session with
            {
                HasWritten = true,
                LastAccessedAt = now,
                SlidingExpiresAt = extended,
                Version = session.Version + 1,
            };

            _sessions[sessionKeyHash] = updated;
            return Task.FromResult<BffSession?>(updated);
        }
    }

    public Task<BffSession?> TryUpdateTokensAsync(
        string sessionKeyHash,
        string encryptedTokens,
        DateTimeOffset now,
        CancellationToken ct)
    {
        lock (_sessionGate)
        {
            if (!_sessions.TryGetValue(sessionKeyHash, out var session))
            {
                return Task.FromResult<BffSession?>(null);
            }

            if (IsExpired(session, now))
            {
                RemoveSessionLocked(sessionKeyHash, session);
                return Task.FromResult<BffSession?>(null);
            }

            var updated = session with
            {
                EncryptedTokens = encryptedTokens,
                LastAccessedAt = now,
                Version = session.Version + 1,
            };

            _sessions[sessionKeyHash] = updated;
            return Task.FromResult<BffSession?>(updated);
        }
    }

    public Task<SessionItemWriteResult> TrySetItemAsync(
        string sessionKeyHash,
        SessionItemNamespace itemNamespace,
        string key,
        string value,
        SessionItemWriteMode mode,
        int maxKeysPerSession,
        TimeSpan guestWrittenSlidingExpiration,
        DateTimeOffset now,
        CancellationToken ct)
    {
        lock (_sessionGate)
        {
            if (!_sessions.TryGetValue(sessionKeyHash, out var session))
            {
                return Task.FromResult(new SessionItemWriteResult(SessionItemWriteStatus.SessionNotFound, null, "session_required"));
            }

            if (IsExpired(session, now))
            {
                RemoveSessionLocked(sessionKeyHash, session);
                return Task.FromResult(new SessionItemWriteResult(SessionItemWriteStatus.SessionNotFound, null, "session_required"));
            }

            var existingItems = itemNamespace == SessionItemNamespace.ServerOnly
                ? session.SafeServerItems
                : session.SafeClientItems;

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

                _sessions[sessionKeyHash] = ApplyItemWriteToSession(session, itemNamespace, updatedDict, guestWrittenSlidingExpiration, now);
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

            _sessions[sessionKeyHash] = ApplyItemWriteToSession(session, itemNamespace, nextDict, guestWrittenSlidingExpiration, now);
            return Task.FromResult(new SessionItemWriteResult(SessionItemWriteStatus.Created, createdEntry));
        }
    }

    public Task<SessionItemDeleteResult> TryRemoveItemAsync(
        string sessionKeyHash,
        SessionItemNamespace itemNamespace,
        string key,
        DateTimeOffset now,
        CancellationToken ct)
    {
        lock (_sessionGate)
        {
            if (!_sessions.TryGetValue(sessionKeyHash, out var session))
            {
                return Task.FromResult(new SessionItemDeleteResult(SessionItemDeleteStatus.SessionNotFound, "session_required"));
            }

            if (IsExpired(session, now))
            {
                RemoveSessionLocked(sessionKeyHash, session);
                return Task.FromResult(new SessionItemDeleteResult(SessionItemDeleteStatus.SessionNotFound, "session_required"));
            }

            var existingItems = itemNamespace == SessionItemNamespace.ServerOnly
                ? session.SafeServerItems
                : session.SafeClientItems;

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

            _sessions[sessionKeyHash] = itemNamespace == SessionItemNamespace.ServerOnly
                ? session with { ServerItems = nextDict, LastAccessedAt = now, Version = session.Version + 1 }
                : session with { ClientItems = nextDict, LastAccessedAt = now, Version = session.Version + 1 };

            return Task.FromResult(new SessionItemDeleteResult(SessionItemDeleteStatus.Deleted));
        }
    }

    private static BffSession ApplyItemWriteToSession(
        BffSession session,
        SessionItemNamespace itemNamespace,
        IReadOnlyDictionary<string, SessionItemEntry> items,
        TimeSpan guestWrittenSlidingExpiration,
        DateTimeOffset now)
    {
        var updated = itemNamespace == SessionItemNamespace.ServerOnly
            ? session with { ServerItems = items, LastAccessedAt = now, Version = session.Version + 1 }
            : session with { ClientItems = items, LastAccessedAt = now, Version = session.Version + 1 };

        if (updated.Kind == SessionKind.Guest && !updated.HasWritten)
        {
            var extendedSliding = now.Add(guestWrittenSlidingExpiration);
            if (extendedSliding > updated.AbsoluteExpiresAt)
            {
                extendedSliding = updated.AbsoluteExpiresAt;
            }

            updated = updated with
            {
                HasWritten = true,
                SlidingExpiresAt = extendedSliding,
            };
        }

        return updated;
    }

    private void SweepExpiredLocked(DateTimeOffset now)
    {
        List<KeyValuePair<string, BffSession>>? expired = null;
        foreach (var kv in _sessions)
        {
            if (IsExpired(kv.Value, now))
            {
                expired ??= [];
                expired.Add(kv);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var kv in expired)
        {
            RemoveSessionLocked(kv.Key, kv.Value);
        }
    }

    private void RemoveSessionLocked(string sessionKeyHash, BffSession removed)
    {
        if (!_sessions.Remove(sessionKeyHash))
        {
            return;
        }

        if (removed.Kind == SessionKind.Guest)
        {
            _liveGuestCount = Math.Max(0, _liveGuestCount - 1);
        }

        if (removed.User is not null)
        {
            RemoveFromIndexLocked(SubjectKey(removed.User.Subject), sessionKeyHash);
            if (!string.IsNullOrEmpty(removed.IdpSessionId))
            {
                RemoveFromIndexLocked(SidOnlyKey(removed.IdpSessionId), sessionKeyHash);
                RemoveFromIndexLocked(SubjectSidKey(removed.User.Subject, removed.IdpSessionId), sessionKeyHash);
            }
        }
        else if (!string.IsNullOrEmpty(removed.IdpSessionId))
        {
            RemoveFromIndexLocked(SidOnlyKey(removed.IdpSessionId), sessionKeyHash);
        }
    }

    private static bool IsExpired(BffSession session, DateTimeOffset now) =>
        now >= session.SlidingExpiresAt || now >= session.AbsoluteExpiresAt;

    private void AddToIndexLocked(string key, string sessionKeyHash)
    {
        if (!_idpIndex.TryGetValue(key, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            _idpIndex[key] = set;
        }

        set.Add(sessionKeyHash);
    }

    private void RemoveFromIndexLocked(string key, string sessionKeyHash)
    {
        if (_idpIndex.TryGetValue(key, out var set))
        {
            set.Remove(sessionKeyHash);
            if (set.Count == 0)
            {
                _idpIndex.Remove(key);
            }
        }
    }

    private static string SubjectKey(string subject) => $"sub:{subject}";
    private static string SidOnlyKey(string sid) => $"sid:{sid}";
    private static string SubjectSidKey(string subject, string sid) => $"sub:{subject}:sid:{sid}";
}

public sealed class InMemoryAuthTransactionStore(TimeProvider timeProvider) : IAuthTransactionStore
{
    private readonly Dictionary<string, (AuthTransaction Tx, string ClientKey, DateTimeOffset ExpiresAt)> _store = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _perClientCount = new(StringComparer.Ordinal);
    private readonly object _capGate = new();
    private int _ops;

    public Task<bool> TrySaveWithinCapAsync(
        string state,
        AuthTransaction transaction,
        string clientPartitionKey,
        TimeSpan ttl,
        int maxPendingTransactions,
        int maxPendingPerClient,
        CancellationToken ct)
    {
        lock (_capGate)
        {
            var now = timeProvider.GetUtcNow();
            var currentForClient = _perClientCount.GetValueOrDefault(clientPartitionKey);

            if (_store.Count >= maxPendingTransactions
                || currentForClient >= maxPendingPerClient
                || (++_ops % 256 == 0))
            {
                SweepExpiredLocked(now);
                currentForClient = _perClientCount.GetValueOrDefault(clientPartitionKey);
            }

            if (_store.Count >= maxPendingTransactions || currentForClient >= maxPendingPerClient)
            {
                return Task.FromResult(false);
            }

            _store[state] = (transaction, clientPartitionKey, now.Add(ttl));
            _perClientCount[clientPartitionKey] = currentForClient + 1;
            return Task.FromResult(true);
        }
    }

    public Task<AuthTransaction?> ConsumeAsync(string state, CancellationToken ct)
    {
        lock (_capGate)
        {
            if (!_store.Remove(state, out var entry))
            {
                return Task.FromResult<AuthTransaction?>(null);
            }

            DecrementClientCountLocked(entry.ClientKey);

            if (timeProvider.GetUtcNow() >= entry.ExpiresAt)
            {
                return Task.FromResult<AuthTransaction?>(null);
            }

            return Task.FromResult<AuthTransaction?>(entry.Tx);
        }
    }

    private void SweepExpiredLocked(DateTimeOffset now)
    {
        List<KeyValuePair<string, (AuthTransaction Tx, string ClientKey, DateTimeOffset ExpiresAt)>>? expired = null;
        foreach (var kv in _store)
        {
            if (now >= kv.Value.ExpiresAt)
            {
                expired ??= [];
                expired.Add(kv);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var kv in expired)
        {
            _store.Remove(kv.Key);
            DecrementClientCountLocked(kv.Value.ClientKey);
        }
    }

    private void DecrementClientCountLocked(string clientKey)
    {
        if (!_perClientCount.TryGetValue(clientKey, out var count))
        {
            return;
        }

        if (count <= 1)
        {
            _perClientCount.Remove(clientKey);
        }
        else
        {
            _perClientCount[clientKey] = count - 1;
        }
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

/// <summary>
/// Fixed-size striped semaphore pool preventing unbounded memory growth across long-lived processes.
/// </summary>
public sealed class KeyedSemaphoreSessionRefreshLock : ISessionRefreshLock
{
    private const int StripeCount = 512;
    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, StripeCount)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();

    public async Task<IAsyncDisposable> AcquireAsync(string sessionKeyHash, CancellationToken ct)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(sessionKeyHash));
        var index = (int)(BitConverter.ToUInt32(hashBytes, 0) % StripeCount);
        var semaphore = _stripes[index];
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

/// <summary>
/// Carries the guest's session items (client and server namespaces) into the new authenticated
/// session, so what a guest saved survives sign-in. The authenticated session is brand new at this
/// point, so the copy cannot overwrite anything or exceed the per-session key cap.
/// </summary>
public sealed class DefaultGuestUpgradeHandler(ILogger<DefaultGuestUpgradeHandler> logger) : IGuestUpgradeHandler
{
    public Task<BffSession> OnUpgradeAsync(BffSession guestSession, BffSession authenticatedSession, CancellationToken ct)
    {
        var upgraded = authenticatedSession with
        {
            ClientItems = Merge(authenticatedSession.SafeClientItems, guestSession.SafeClientItems),
            ServerItems = Merge(authenticatedSession.SafeServerItems, guestSession.SafeServerItems),
        };

        logger.LogInformation(
            "Upgraded guest session {GuestId} into authenticated subject {Subject}, carrying {ItemCount} session items",
            guestSession.GuestId,
            authenticatedSession.User?.Subject,
            guestSession.SafeClientItems.Count + guestSession.SafeServerItems.Count);
        return Task.FromResult(upgraded);
    }

    private static Dictionary<string, SessionItemEntry> Merge(
        IReadOnlyDictionary<string, SessionItemEntry> target,
        IReadOnlyDictionary<string, SessionItemEntry> source)
    {
        var merged = new Dictionary<string, SessionItemEntry>(target, StringComparer.Ordinal);
        foreach (var (key, entry) in source)
        {
            merged.TryAdd(key, entry);
        }

        return merged;
    }
}
