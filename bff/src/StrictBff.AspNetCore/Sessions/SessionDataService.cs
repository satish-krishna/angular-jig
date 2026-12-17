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

    public async Task<SessionItemWriteResult> SetAsync(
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

        var effectiveMode = mode ?? _options.SessionData.DefaultWriteMode;
        if (!_options.SessionData.AllowModeOverridePerKey && mode.HasValue && mode.Value != _options.SessionData.DefaultWriteMode)
        {
            return new SessionItemWriteResult(SessionItemWriteStatus.ModeNotAllowed, null, "session_item_mode_not_allowed");
        }

        var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, ct);
        if (session is null)
        {
            return new SessionItemWriteResult(SessionItemWriteStatus.SessionNotFound, null, "session_required");
        }

        return await sessionStore.TrySetItemAsync(
            session.SessionKeyHash,
            key,
            value,
            effectiveMode,
            _options.SessionData.MaxKeysPerSession,
            _options.Guest.SlidingExpiration,
            timeProvider.GetUtcNow(),
            ct);
    }

    public async Task<SessionItemEntry?> GetAsync(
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

        return session.SafeItems.TryGetValue(key, out var entry) ? entry : null;
    }

    public async Task<string?> GetValueAsync(
        HttpContext context,
        string key,
        CancellationToken ct = default)
    {
        var entry = await GetAsync(context, key, ct);
        return entry?.Value;
    }

    public async Task<IReadOnlyDictionary<string, SessionItemEntry>?> GetAllAsync(
        HttpContext context,
        CancellationToken ct = default)
    {
        if (!_options.SessionData.Enabled)
        {
            return null;
        }

        var session = await lifecycle.GetCurrentSessionAsync(context, extendSliding: true, ct);
        return session?.SafeItems;
    }

    public async Task<SessionItemDeleteResult> RemoveAsync(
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
            key,
            timeProvider.GetUtcNow(),
            ct);
    }

    public static bool TryParseWriteMode(string? raw, out SessionItemWriteMode? parsed)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            parsed = null;
            return true;
        }

        if (string.Equals(raw, "writeOnce", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "write_once", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "once", StringComparison.OrdinalIgnoreCase))
        {
            parsed = SessionItemWriteMode.WriteOnce;
            return true;
        }

        if (string.Equals(raw, "mutable", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "multiple", StringComparison.OrdinalIgnoreCase))
        {
            parsed = SessionItemWriteMode.Mutable;
            return true;
        }

        parsed = null;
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
