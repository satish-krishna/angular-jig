using StrictBff.AspNetCore.Configuration;

namespace StrictBff.AspNetCore.Sessions;

public enum SessionKind
{
    Guest,
    Authenticated,
}

/// <summary>
/// Persisted OAuth tokens. The id_token is intentionally NOT persisted after validation
/// and is never emitted to the browser (including on logout).
/// </summary>
public sealed record TokenSet(
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset AccessTokenExpiresAt);

public sealed record UserProfile(
    string Subject,
    string? Name,
    string? Email,
    IReadOnlyList<string> Roles);

public sealed record SessionItemEntry(
    string Value,
    SessionItemWriteMode Mode,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public enum SessionItemWriteStatus
{
    Created,
    Updated,
    AlreadySet,
    CapacityReached,
    SessionNotFound,
    Disabled,
    ModeNotAllowed,
    InvalidInput,
}

public enum SessionItemDeleteStatus
{
    Deleted,
    NotFound,
    ImmutableWriteOnce,
    SessionNotFound,
    Disabled,
    InvalidInput,
}

public sealed record SessionItemWriteResult(
    SessionItemWriteStatus Status,
    SessionItemEntry? Entry = null,
    string? Error = null)
{
    public bool Succeeded => Status is SessionItemWriteStatus.Created or SessionItemWriteStatus.Updated;
}

public sealed record SessionItemDeleteResult(
    SessionItemDeleteStatus Status,
    string? Error = null)
{
    public bool Succeeded => Status == SessionItemDeleteStatus.Deleted;
}

public sealed record BffSession(
    string SessionKeyHash,
    string PublicSessionId,
    SessionKind Kind,
    string? GuestId,
    string? IdpSessionId,
    UserProfile? User,
    string? EncryptedTokens,
    IReadOnlyDictionary<string, string> GuestData,
    bool HasWritten,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastAccessedAt,
    DateTimeOffset SlidingExpiresAt,
    DateTimeOffset AbsoluteExpiresAt,
    string? GuestUpgradeStatus = null,
    IReadOnlyDictionary<string, SessionItemEntry>? Items = null)
{
    private static readonly IReadOnlyDictionary<string, SessionItemEntry> EmptyItems =
        new Dictionary<string, SessionItemEntry>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, SessionItemEntry> SafeItems => Items ?? EmptyItems;
}

public sealed record AuthTransaction(
    string TxId,
    string TxKey,
    string CodeVerifier,
    string Nonce,
    string ReturnUrl,
    string? PreviousSessionKeyHash,
    bool PreviousSessionWasGuest,
    string? PreviousGuestId,
    DateTimeOffset CreatedAt);

public sealed record GuestPolicyDto(
    bool Enabled,
    string Mode,
    bool AutoCreateOnApiWrite);

public sealed record SessionResponseDto(
    string Kind,
    string? PublicSessionId,
    string? GuestId,
    UserProfile? User,
    DateTimeOffset? ExpiresAt,
    GuestPolicyDto GuestPolicy,
    string LoginUrl,
    string? GuestUpgradeStatus = null);

public sealed record SessionItemDto(
    string Key,
    string Value,
    string Mode,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record SessionItemsListResponse(IReadOnlyList<SessionItemDto> Items);

public sealed record SetSessionItemRequest(
    string? Value,
    string? Mode = null);

public sealed record CallbackCompleteRequest(
    string? Code,
    string? State,
    string? Error,
    string? ErrorDescription,
    string? Iss = null);

public sealed record CallbackCompleteResponse(
    string RedirectTo,
    string? Error = null);

public sealed record LogoutResponse(string? EndSessionUrl);
