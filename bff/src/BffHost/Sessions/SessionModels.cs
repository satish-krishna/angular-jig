namespace BffHost.Sessions;

public enum SessionKind
{
    Guest,
    Authenticated,
}

public sealed record TokenSet(
    string AccessToken,
    string? RefreshToken,
    string? IdToken,
    DateTimeOffset AccessTokenExpiresAt);

public sealed record UserProfile(
    string Subject,
    string? Name,
    string? Email,
    IReadOnlyList<string> Roles);

public sealed record BffSession(
    string SessionId,
    string PublicSessionId,
    SessionKind Kind,
    string? GuestId,
    string? IdpSessionId,
    UserProfile? User,
    string? EncryptedTokens,
    IReadOnlyDictionary<string, string> GuestData,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastAccessedAt,
    DateTimeOffset SlidingExpiresAt,
    DateTimeOffset AbsoluteExpiresAt,
    string? GuestUpgradeStatus = null);

public sealed record AuthTransaction(
    string TxId,
    string CodeVerifier,
    string Nonce,
    string ReturnUrl,
    string? PreviousGuestSessionId,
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

public sealed record CallbackCompleteRequest(
    string? Code,
    string? State,
    string? Error,
    string? ErrorDescription);

public sealed record CallbackCompleteResponse(
    string RedirectTo,
    string? Error = null);

public sealed record LogoutResponse(string? EndSessionUrl);
