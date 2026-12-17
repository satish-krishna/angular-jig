using System.Text.RegularExpressions;
using StrictBff.AspNetCore.Configuration;
using StrictBff.AspNetCore.Oidc;
using Microsoft.Extensions.Options;

namespace StrictBff.AspNetCore.Sessions;

public sealed record TokenAcquisitionResult(bool Success, string? AccessToken, bool SessionExpired);

public sealed record LoginCompletionResult(bool Success, string RedirectTo, string? Error = null);

public sealed partial class SessionLifecycleService(
    IOptions<BffOptions> options,
    ISessionStore sessionStore,
    IAuthTransactionStore txStore,
    ISessionRefreshLock refreshLock,
    ITokenProtector tokenProtector,
    BffCookieService cookieService,
    OidcClientService oidcClient,
    IEnumerable<IGuestUpgradeHandler> upgradeHandlers,
    TimeProvider timeProvider,
    ILogger<SessionLifecycleService> logger)
{
    private readonly BffOptions _options = options.Value;

    public GuestPolicyDto BuildGuestPolicy() => new(
        _options.Guest.Enabled,
        _options.Guest.Mode == GuestSessionMode.Eager ? "eager" : "lazy",
        _options.Guest.AutoCreateOnApiWrite);

    public async Task<BffSession?> GetCurrentSessionAsync(
        HttpContext context,
        bool extendSliding,
        CancellationToken ct)
    {
        var rawSessionId = cookieService.ReadSessionId(context.Request);
        if (string.IsNullOrEmpty(rawSessionId))
        {
            return null;
        }

        var sessionKeyHash = BffCookieService.HashSessionId(rawSessionId);
        var session = await sessionStore.GetAsync(sessionKeyHash, ct);
        if (session is null)
        {
            return null;
        }

        if (!extendSliding)
        {
            return session;
        }

        var now = timeProvider.GetUtcNow();
        var slidingWindow = session.Kind == SessionKind.Guest
            ? (session.HasWritten ? _options.Guest.SlidingExpiration : _options.Guest.UntouchedIdleExpiration)
            : _options.AuthenticatedSlidingExpiration;

        if (now - session.LastAccessedAt >= TimeSpan.FromTicks(slidingWindow.Ticks / 5))
        {
            var newSliding = now.Add(slidingWindow);
            if (newSliding > session.AbsoluteExpiresAt)
            {
                newSliding = session.AbsoluteExpiresAt;
            }

            var updated = session with
            {
                LastAccessedAt = now,
                SlidingExpiresAt = newSliding,
            };

            await sessionStore.SetAsync(updated, ct);
            return updated;
        }

        return session;
    }

    public SessionResponseDto ToSessionDto(BffSession? session)
    {
        var policy = BuildGuestPolicy();
        if (session is null)
        {
            return new SessionResponseDto(
                Kind: "anonymous",
                PublicSessionId: null,
                GuestId: null,
                User: null,
                ExpiresAt: null,
                GuestPolicy: policy,
                LoginUrl: "/bff/login");
        }

        var effectiveExpiry = session.SlidingExpiresAt < session.AbsoluteExpiresAt
            ? session.SlidingExpiresAt
            : session.AbsoluteExpiresAt;

        return new SessionResponseDto(
            Kind: session.Kind == SessionKind.Authenticated ? "authenticated" : "guest",
            PublicSessionId: session.PublicSessionId,
            GuestId: session.GuestId,
            User: session.User,
            ExpiresAt: effectiveExpiry,
            GuestPolicy: policy,
            LoginUrl: "/bff/login",
            GuestUpgradeStatus: session.GuestUpgradeStatus);
    }

    public async Task<BffSession?> CreateGuestSessionAsync(
        HttpResponse response,
        bool hasWritten,
        CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        var rawSessionId = cookieService.GenerateOpaqueId();
        var sessionKeyHash = BffCookieService.HashSessionId(rawSessionId);
        var publicSessionId = cookieService.GenerateOpaqueId();
        var guestId = cookieService.GenerateGuestId();

        var initialIdle = hasWritten ? _options.Guest.SlidingExpiration : _options.Guest.UntouchedIdleExpiration;
        var slidingExpiresAt = now.Add(initialIdle);
        var absoluteExpiresAt = now.Add(_options.Guest.AbsoluteExpiration);
        if (slidingExpiresAt > absoluteExpiresAt)
        {
            slidingExpiresAt = absoluteExpiresAt;
        }

        var session = new BffSession(
            SessionKeyHash: sessionKeyHash,
            PublicSessionId: publicSessionId,
            Kind: SessionKind.Guest,
            GuestId: guestId,
            IdpSessionId: null,
            User: null,
            EncryptedTokens: null,
            GuestData: new Dictionary<string, string>(StringComparer.Ordinal),
            HasWritten: hasWritten,
            CreatedAt: now,
            LastAccessedAt: now,
            SlidingExpiresAt: slidingExpiresAt,
            AbsoluteExpiresAt: absoluteExpiresAt);

        var created = await sessionStore.TryCreateGuestWithinCapAsync(
            session,
            _options.Guest.MaxLiveGuestSessions,
            ct);
        if (!created)
        {
            logger.LogWarning("Guest session cap ({Cap}) reached; rejecting new guest session.", _options.Guest.MaxLiveGuestSessions);
            return null;
        }

        cookieService.SetSessionCookie(response, rawSessionId, absoluteExpiresAt);
        return session;
    }

    public async Task<BffSession> MarkGuestWrittenAsync(BffSession guestSession, CancellationToken ct)
    {
        if (guestSession.Kind != SessionKind.Guest || guestSession.HasWritten)
        {
            return guestSession;
        }

        var now = timeProvider.GetUtcNow();
        var extendedSliding = now.Add(_options.Guest.SlidingExpiration);
        if (extendedSliding > guestSession.AbsoluteExpiresAt)
        {
            extendedSliding = guestSession.AbsoluteExpiresAt;
        }

        var updated = guestSession with
        {
            HasWritten = true,
            LastAccessedAt = now,
            SlidingExpiresAt = extendedSliding,
        };

        await sessionStore.SetAsync(updated, ct);
        return updated;
    }

    public async Task<string?> StartLoginAsync(HttpContext context, string? returnUrl, CancellationToken ct)
    {
        var safeReturnUrl = NormalizeLocalReturnUrl(returnUrl);
        var currentSession = await GetCurrentSessionAsync(context, extendSliding: false, ct);

        var pkce = oidcClient.CreatePkcePair();
        var state = cookieService.GenerateOpaqueId();
        var nonce = cookieService.GenerateOpaqueId();
        var txId = cookieService.GenerateOpaqueId();
        var txKey = cookieService.GenerateTxKey();

        var transaction = new AuthTransaction(
            TxId: txId,
            TxKey: txKey,
            CodeVerifier: pkce.CodeVerifier,
            Nonce: nonce,
            ReturnUrl: safeReturnUrl,
            PreviousSessionKeyHash: currentSession?.SessionKeyHash,
            PreviousSessionWasGuest: currentSession?.Kind == SessionKind.Guest,
            PreviousGuestId: currentSession?.Kind == SessionKind.Guest ? currentSession.GuestId : null,
            CreatedAt: timeProvider.GetUtcNow());

        var saved = await txStore.TrySaveWithinCapAsync(
            state,
            transaction,
            _options.AuthTransactionTtl,
            _options.MaxPendingAuthTransactions,
            ct);
        if (!saved)
        {
            logger.LogWarning("Pending auth transaction cap ({Cap}) reached; rejecting new login start.", _options.MaxPendingAuthTransactions);
            return null;
        }

        cookieService.SetTxCookie(context.Response, txKey, txId, _options.AuthTransactionTtl);

        var redirectUri = BuildAbsoluteUri(context.Request, _options.Oidc.CallbackPath);
        return await oidcClient.BuildAuthorizeUrlAsync(redirectUri, state, nonce, pkce.CodeChallenge, ct);
    }

    public async Task<LoginCompletionResult> CompleteLoginAsync(
        HttpContext context,
        CallbackCompleteRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.State))
        {
            return new LoginCompletionResult(false, BuildSignInErrorRedirect("invalid_callback"), "invalid_callback");
        }

        // Any attempt with a given state consumes the transaction atomically (single-use).
        var transaction = await txStore.ConsumeAsync(request.State, ct);
        if (transaction is null)
        {
            return new LoginCompletionResult(false, BuildSignInErrorRedirect("invalid_or_expired_state"), "invalid_or_expired_state");
        }

        var txCookie = cookieService.ReadTxId(context.Request, transaction.TxKey);
        cookieService.ClearTxCookie(context.Response, transaction.TxKey);

        if (!string.IsNullOrEmpty(request.Error))
        {
            return new LoginCompletionResult(
                Success: false,
                RedirectTo: BuildSignInErrorRedirect(request.Error),
                Error: request.Error);
        }

        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return new LoginCompletionResult(false, BuildSignInErrorRedirect("invalid_callback"), "invalid_callback");
        }

        if (!BffCookieService.ConstantTimeEquals(transaction.TxId, txCookie))
        {
            logger.LogWarning("Rejected OAuth callback due to missing or mismatched per-transaction cookie (possible Login CSRF).");
            return new LoginCompletionResult(false, BuildSignInErrorRedirect("login_csrf_detected"), "login_csrf_detected");
        }

        if (!await oidcClient.ValidateCallbackIssuerAsync(request.Iss, ct))
        {
            logger.LogWarning("Rejected OAuth callback due to RFC 9207 'iss' parameter mismatch.");
            return new LoginCompletionResult(false, BuildSignInErrorRedirect("issuer_mismatch"), "issuer_mismatch");
        }

        var redirectUri = BuildAbsoluteUri(context.Request, _options.Oidc.CallbackPath);
        CodeExchangeResult exchange;
        IdTokenValidationResult idValidation;
        try
        {
            exchange = await oidcClient.ExchangeCodeAsync(request.Code, transaction.CodeVerifier, redirectUri, ct);
            if (string.IsNullOrEmpty(exchange.RawIdToken))
            {
                return new LoginCompletionResult(false, BuildSignInErrorRedirect("missing_id_token"), "missing_id_token");
            }

            idValidation = await oidcClient.ValidateIdTokenAsync(exchange.RawIdToken, transaction.Nonce, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OIDC code exchange or ID token validation failed.");
            return new LoginCompletionResult(false, BuildSignInErrorRedirect("token_exchange_failed"), "token_exchange_failed");
        }

        var now = timeProvider.GetUtcNow();
        // Always mint a brand-new 256-bit sessionId (session fixation defense, including re-login).
        var newRawSessionId = cookieService.GenerateOpaqueId();
        var newSessionKeyHash = BffCookieService.HashSessionId(newRawSessionId);
        var publicSessionId = cookieService.GenerateOpaqueId();
        var slidingExpiresAt = now.Add(_options.AuthenticatedSlidingExpiration);
        var absoluteExpiresAt = now.Add(_options.AuthenticatedAbsoluteExpiration);
        var encryptedTokens = tokenProtector.Protect(newSessionKeyHash, exchange.Tokens);

        var authSession = new BffSession(
            SessionKeyHash: newSessionKeyHash,
            PublicSessionId: publicSessionId,
            Kind: SessionKind.Authenticated,
            GuestId: null,
            IdpSessionId: idValidation.SessionId,
            User: idValidation.Profile,
            EncryptedTokens: encryptedTokens,
            GuestData: new Dictionary<string, string>(StringComparer.Ordinal),
            HasWritten: true,
            CreatedAt: now,
            LastAccessedAt: now,
            SlidingExpiresAt: slidingExpiresAt,
            AbsoluteExpiresAt: absoluteExpiresAt);

        string? guestUpgradeStatus = null;
        if (!string.IsNullOrEmpty(transaction.PreviousSessionKeyHash))
        {
            if (transaction.PreviousSessionWasGuest)
            {
                // Re-check that the browser's current guest cookie still matches prevGuestSession before merging.
                var currentRawCookie = cookieService.ReadSessionId(context.Request);
                var currentHash = string.IsNullOrEmpty(currentRawCookie)
                    ? null
                    : BffCookieService.HashSessionId(currentRawCookie);

                if (BffCookieService.ConstantTimeEquals(currentHash, transaction.PreviousSessionKeyHash))
                {
                    var guestSession = await sessionStore.GetAsync(transaction.PreviousSessionKeyHash, ct);
                    if (guestSession is not null
                        && guestSession.Kind == SessionKind.Guest
                        && BffCookieService.ConstantTimeEquals(guestSession.GuestId, transaction.PreviousGuestId))
                    {
                        try
                        {
                            foreach (var handler in upgradeHandlers)
                            {
                                await handler.OnUpgradeAsync(guestSession, authSession, ct);
                            }

                            guestUpgradeStatus = "succeeded";
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(
                                ex,
                                "Guest upgrade handler failed for guest {GuestId}; login will proceed.",
                                guestSession.GuestId);
                            guestUpgradeStatus = "failed";
                        }
                    }
                }
                else
                {
                    guestUpgradeStatus = "skipped_cookie_mismatch";
                }
            }

            // Always delete the previous session (whether guest or previously authenticated; never merge two users).
            await sessionStore.DeleteAsync(transaction.PreviousSessionKeyHash, ct);
        }

        authSession = authSession with { GuestUpgradeStatus = guestUpgradeStatus };
        await sessionStore.SetAsync(authSession, ct);
        await sessionStore.IndexIdpSessionAsync(idValidation.Profile.Subject, idValidation.SessionId, newSessionKeyHash, ct);

        cookieService.SetSessionCookie(context.Response, newRawSessionId, absoluteExpiresAt);
        return new LoginCompletionResult(true, NormalizeLocalReturnUrl(transaction.ReturnUrl));
    }

    public async Task<TokenAcquisitionResult> EnsureFreshAccessTokenAsync(
        HttpContext context,
        BffSession session,
        CancellationToken ct)
    {
        if (session.Kind != SessionKind.Authenticated || string.IsNullOrEmpty(session.EncryptedTokens))
        {
            return new TokenAcquisitionResult(false, null, SessionExpired: false);
        }

        var tokens = tokenProtector.Unprotect(session.SessionKeyHash, session.EncryptedTokens);
        var now = timeProvider.GetUtcNow();
        if (now < tokens.AccessTokenExpiresAt - _options.RefreshSkew)
        {
            return new TokenAcquisitionResult(true, tokens.AccessToken, SessionExpired: false);
        }

        await using var _ = await refreshLock.AcquireAsync(session.SessionKeyHash, ct);

        var latestSession = await sessionStore.GetAsync(session.SessionKeyHash, ct);
        if (latestSession is null || string.IsNullOrEmpty(latestSession.EncryptedTokens))
        {
            cookieService.ClearSessionCookie(context.Response);
            return new TokenAcquisitionResult(false, null, SessionExpired: true);
        }

        var latestTokens = tokenProtector.Unprotect(latestSession.SessionKeyHash, latestSession.EncryptedTokens);
        now = timeProvider.GetUtcNow();
        if (now < latestTokens.AccessTokenExpiresAt - _options.RefreshSkew)
        {
            return new TokenAcquisitionResult(true, latestTokens.AccessToken, SessionExpired: false);
        }

        if (string.IsNullOrEmpty(latestTokens.RefreshToken))
        {
            await sessionStore.DeleteAsync(latestSession.SessionKeyHash, ct);
            cookieService.ClearSessionCookie(context.Response);
            return new TokenAcquisitionResult(false, null, SessionExpired: true);
        }

        var refreshed = await oidcClient.RefreshTokenAsync(latestTokens.RefreshToken, ct);
        if (refreshed is null)
        {
            await sessionStore.DeleteAsync(latestSession.SessionKeyHash, ct);
            cookieService.ClearSessionCookie(context.Response);
            return new TokenAcquisitionResult(false, null, SessionExpired: true);
        }

        var updatedSession = latestSession with
        {
            EncryptedTokens = tokenProtector.Protect(latestSession.SessionKeyHash, refreshed),
            LastAccessedAt = timeProvider.GetUtcNow(),
        };
        await sessionStore.SetAsync(updatedSession, ct);
        return new TokenAcquisitionResult(true, refreshed.AccessToken, SessionExpired: false);
    }

    public async Task<LogoutResponse> LogoutAsync(HttpContext context, CancellationToken ct)
    {
        var session = await GetCurrentSessionAsync(context, extendSliding: false, ct);
        cookieService.ClearSessionCookie(context.Response);

        if (session is null)
        {
            return new LogoutResponse(null);
        }

        string? endSessionUrl = null;
        if (session.Kind == SessionKind.Authenticated && !string.IsNullOrEmpty(session.EncryptedTokens))
        {
            var tokens = tokenProtector.Unprotect(session.SessionKeyHash, session.EncryptedTokens);
            if (!string.IsNullOrEmpty(tokens.RefreshToken))
            {
                await oidcClient.RevokeRefreshTokenAsync(tokens.RefreshToken, ct);
            }

            var postLogoutUri = BuildAbsoluteUri(context.Request, _options.PostLogoutRedirectPath);
            var logoutHint = session.User?.Email ?? session.User?.Name;
            endSessionUrl = await oidcClient.BuildEndSessionUrlAsync(logoutHint, postLogoutUri, ct);
        }

        await sessionStore.DeleteAsync(session.SessionKeyHash, ct);
        return new LogoutResponse(endSessionUrl);
    }

    public async Task<bool> HandleBackchannelLogoutAsync(string logoutToken, CancellationToken ct)
    {
        try
        {
            var result = await oidcClient.ValidateLogoutTokenAsync(logoutToken, ct);
            if (string.IsNullOrEmpty(result.Subject))
            {
                return false;
            }

            var sessionKeyHashes = await sessionStore.FindByIdpSessionAsync(result.Subject, result.SessionId, ct);
            foreach (var keyHash in sessionKeyHashes)
            {
                await sessionStore.DeleteAsync(keyHash, ct);
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Rejected invalid back-channel logout token.");
            return false;
        }
    }

    /// <summary>
    /// Strict local returnUrl validation: must start with a single '/', rejecting '//', '/\',
    /// encoded backslash (%5C), and raw or percent-encoded control characters.
    /// </summary>
    public static string NormalizeLocalReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return "/";
        }

        var trimmed = returnUrl.Trim();
        if (!trimmed.StartsWith('/')
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("/\\", StringComparison.Ordinal)
            || trimmed.Contains('\\')
            || trimmed.Contains("%5c", StringComparison.OrdinalIgnoreCase)
            || HasRawControlChars(trimmed)
            || EncodedControlCharRegex().IsMatch(trimmed))
        {
            return "/";
        }

        return Uri.TryCreate(trimmed, UriKind.Relative, out _) ? trimmed : "/";
    }

    private static bool HasRawControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex("%(0[0-9a-fA-F]|1[0-9a-fA-F]|7[fF])", RegexOptions.CultureInvariant)]
    private static partial Regex EncodedControlCharRegex();

    private string BuildSignInErrorRedirect(string errorCode)
    {
        var basePath = NormalizeLocalReturnUrl(_options.SignInErrorPath);
        var separator = basePath.Contains('?') ? '&' : '?';
        return $"{basePath}{separator}error={Uri.EscapeDataString(errorCode)}";
    }

    private static string BuildAbsoluteUri(HttpRequest request, string relativePath)
    {
        var normalized = relativePath.StartsWith('/') ? relativePath : $"/{relativePath}";
        return $"{request.Scheme}://{request.Host}{normalized}";
    }
}
