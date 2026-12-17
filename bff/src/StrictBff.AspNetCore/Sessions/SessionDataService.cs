using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using StrictBff.AspNetCore.Configuration;

namespace StrictBff.AspNetCore.Sessions;

public sealed partial class SessionDataService(
    IOptions<BffOptions> options,
    ISessionStore sessionStore,
    SessionLifecycleService lifecycle,
    TimeProvider timeProvider) : ISessionDataService
{
    private readonly BffOptions _options = options.Value;

    public async Task<SessionItemWriteResult> SetServerItemAsync(
        HttpContext context,
        string key,
        string value,
        SessionItemWriteMode? mode = null,
        CancellationToken ct = default)
    {
        if (!_options.SessionData.Enabled)
        {
            return new SessionItemWriteResult(SessionItemWriteStatus.Disabled, null, "session_data_disabled");
        }

        if (!IsValidKey(key, _options.SessionData.MaxKeyLength))
        {
            return new SessionItemWriteResult(SessionItemWriteStatus.InvalidInput, null, "invalid_session_item_key");
        }

        if (value is null || value.Length > _options.SessionData.MaxValueLength)
        {
            return new SessionItemWriteResult(SessionItemWriteStatus.InvalidInput, null, "invalid_session_item_value");
        }

        var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, ct);
        if (session is null)
        {
            return new SessionItemWriteResult(SessionItemWriteStatus.SessionNotFound, null, "session_required");
        }

        var effectiveMode = mode ?? _options.SessionData.ServerDefaultWriteMode;
        return await sessionStore.TrySetItemAsync(
            session.SessionKeyHash,
            SessionItemNamespace.ServerOnly,
            key,
            value,
            effectiveMode,
            _options.SessionData.MaxKeysPerSession,
            _options.Guest.SlidingExpiration,
            timeProvider.GetUtcNow(),
            ct);
    }

    public async Task<SessionItemEntry?> GetServerItemAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default)
    {
        if (!_options.SessionData.Enabled || !IsValidKey(key, _options.SessionData.MaxKeyLength))
        {
            return null;
        }

        var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, ct);
        if (session is null)
        {
            return null;
        }

        return session.SafeServerItems.TryGetValue(key, out var entry) ? entry : null;
    }

    public async Task<string?> GetServerValueAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default)
    {
        var entry = await GetServerItemAsync(context, key, ct);
        return entry?.Value;
    }

    public async Task<IReadOnlyDictionary<string, SessionItemEntry>?> GetAllServerItemsAsync(
        HttpContext context,
        CancellationToken ct = default)
    {
        if (!_options.SessionData.Enabled)
        {
            return null;
        }

        var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, ct);
        return session?.SafeServerItems;
    }

    public async Task<SessionItemDeleteResult> RemoveServerItemAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default)
    {
        if (!_options.SessionData.Enabled)
        {
            return new SessionItemDeleteResult(SessionItemDeleteStatus.Disabled, "session_data_disabled");
        }

        if (!IsValidKey(key, _options.SessionData.MaxKeyLength))
        {
            return new SessionItemDeleteResult(SessionItemDeleteStatus.InvalidInput, "invalid_session_item_key");
        }

        var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, ct);
        if (session is null)
        {
            return new SessionItemDeleteResult(SessionItemDeleteStatus.SessionNotFound, "session_required");
        }

        return await sessionStore.TryRemoveItemAsync(
            session.SessionKeyHash,
            SessionItemNamespace.ServerOnly,
            key,
            timeProvider.GetUtcNow(),
            ct);
    }

    public async Task<SessionItemWriteResult> SetClientItemAsync(
        HttpContext context,
        string key,
        string value,
        CancellationToken ct = default)
    {
        if (!_options.SessionData.Enabled)
        {
            return new SessionItemWriteResult(SessionItemWriteStatus.Disabled, null, "session_data_disabled");
        }

        if (!IsValidKey(key, _options.SessionData.MaxKeyLength))
        {
            return new SessionItemWriteResult(SessionItemWriteStatus.InvalidInput, null, "invalid_session_item_key");
        }

        if (value is null || value.Length > _options.SessionData.MaxValueLength)
        {
            return new SessionItemWriteResult(SessionItemWriteStatus.InvalidInput, null, "invalid_session_item_value");
        }

        if (!TryResolveClientKeyMode(key, out var configuredMode))
        {
            return new SessionItemWriteResult(SessionItemWriteStatus.KeyNotAllowed, null, "session_item_key_not_allowed");
        }

        var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, ct);
        if (session is null)
        {
            return new SessionItemWriteResult(SessionItemWriteStatus.SessionNotFound, null, "session_required");
        }

        return await sessionStore.TrySetItemAsync(
            session.SessionKeyHash,
            SessionItemNamespace.Client,
            key,
            value,
            configuredMode,
            _options.SessionData.MaxKeysPerSession,
            _options.Guest.SlidingExpiration,
            timeProvider.GetUtcNow(),
            ct);
    }

    public async Task<SessionItemEntry?> GetClientItemAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default)
    {
        if (!_options.SessionData.Enabled || !IsValidKey(key, _options.SessionData.MaxKeyLength))
        {
            return null;
        }

        var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, ct);
        if (session is null)
        {
            return null;
        }

        return session.SafeClientItems.TryGetValue(key, out var entry) ? entry : null;
    }

    public async Task<IReadOnlyDictionary<string, SessionItemEntry>?> GetAllClientItemsAsync(
        HttpContext context,
        CancellationToken ct = default)
    {
        if (!_options.SessionData.Enabled)
        {
            return null;
        }

        var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, ct);
        return session?.SafeClientItems;
    }

    public async Task<SessionItemDeleteResult> RemoveClientItemAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default)
    {
        if (!_options.SessionData.Enabled)
        {
            return new SessionItemDeleteResult(SessionItemDeleteStatus.Disabled, "session_data_disabled");
        }

        if (!IsValidKey(key, _options.SessionData.MaxKeyLength))
        {
            return new SessionItemDeleteResult(SessionItemDeleteStatus.InvalidInput, "invalid_session_item_key");
        }

        if (!TryResolveClientKeyMode(key, out _))
        {
            return new SessionItemDeleteResult(SessionItemDeleteStatus.KeyNotAllowed, "session_item_key_not_allowed");
        }

        var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, ct);
        if (session is null)
        {
            return new SessionItemDeleteResult(SessionItemDeleteStatus.SessionNotFound, "session_required");
        }

        return await sessionStore.TryRemoveItemAsync(
            session.SessionKeyHash,
            SessionItemNamespace.Client,
            key,
            timeProvider.GetUtcNow(),
            ct);
    }

    private bool TryResolveClientKeyMode(string key, out SessionItemWriteMode mode)
    {
        if (_options.SessionData.ClientAllowedKeys.TryGetValue(key, out mode))
        {
            return true;
        }

        if (_options.SessionData.AllowUnlistedClientKeys)
        {
            mode = _options.SessionData.ClientDefaultWriteMode;
            return true;
        }

        mode = SessionItemWriteMode.WriteOnce;
        return false;
    }

    public static string FormatWriteMode(SessionItemWriteMode mode) =>
        mode == SessionItemWriteMode.WriteOnce ? "writeOnce" : "mutable";

    public static SessionItemDto ToDto(string key, SessionItemEntry entry) =>
        new(key, entry.Value, FormatWriteMode(entry.Mode), entry.CreatedAt, entry.UpdatedAt);

    public static bool IsValidKey(string? key, int maxLength) =>
        !string.IsNullOrEmpty(key)
        && key.Length <= maxLength
        && ValidKeyRegex().IsMatch(key);

    [GeneratedRegex("^[A-Za-z0-9._:-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidKeyRegex();
}
