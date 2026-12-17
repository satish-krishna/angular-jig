using BffHost.Configuration;
using BffHost.Oidc;
using Microsoft.Extensions.Options;

namespace BffHost.Sessions;

public sealed record TokenAcquisitionResult(bool Success, string? AccessToken, bool SessionExpired);

public sealed record LoginCompletionResult(bool Success, string RedirectTo, string? Error = null);

public sealed class SessionLifecycleService(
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
        var sessionId = cookieService.ReadSessionId(context.Request);
        if (string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        var session = await sessionStore.GetAsync(sessionId, ct);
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
            ? _options.Guest.SlidingExpiration
            : _options.AuthenticatedSlidingExpiration;

        // Throttle sliding TTL writes to avoid hammering the store on every request.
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

    public async Task<BffSession> CreateGuestSessionAsync(HttpResponse response, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        var sessionId = cookieService.GenerateOpaqueId();
        var publicSessionId = cookieService.GenerateOpaqueId();
        var guestId = cookieService.GenerateGuestId();
        var slidingExpiresAt = now.Add(_options.Guest.SlidingExpiration);
        var absoluteExpiresAt = now.Add(_options.Guest.AbsoluteExpiration);

        var session = new BffSession(
            SessionId: sessionId,
            PublicSessionId: publicSessionId,
            Kind: SessionKind.Guest,
            GuestId: guestId,
            IdpSessionId: null,
            User: null,
            EncryptedTokens: null,
            GuestData: new Dictionary<string, string>(StringComparer.Ordinal),
            CreatedAt: now,
            LastAccessedAt: now,
            SlidingExpiresAt: slidingExpiresAt,
            AbsoluteExpiresAt: absoluteExpiresAt);

        await sessionStore.SetAsync(session, ct);
        cookieService.SetSessionCookie(response, sessionId, absoluteExpiresAt);
        return session;
    }

    public async Task<string> StartLoginAsync(HttpContext context, string? returnUrl, CancellationToken ct)
    {
        var safeReturnUrl = NormalizeLocalReturnUrl(returnUrl);
        var currentSession = await GetCurrentSessionAsync(context, extendSliding: false, ct);
        var previousGuestSessionId = currentSession?.Kind == SessionKind.Guest ? currentSession.SessionId : null;
        var previousGuestId = currentSession?.Kind == SessionKind.Guest ? currentSession.GuestId : null;

        var pkce = oidcClient.CreatePkcePair();
        var state = cookieService.GenerateOpaqueId();
        var nonce = cookieService.GenerateOpaqueId();
        var txId = cookieService.GenerateOpaqueId();

        var transaction = new AuthTransaction(
            TxId: txId,
            CodeVerifier: pkce.CodeVerifier,
            Nonce: nonce,
            ReturnUrl: safeReturnUrl,
            PreviousGuestSessionId: previousGuestSessionId,
            PreviousGuestId: previousGuestId,
            CreatedAt: timeProvider.GetUtcNow());

        await txStore.SaveAsync(state, transaction, _options.AuthTransactionTtl, ct);
        cookieService.SetTxCookie(context.Response, txId, _options.AuthTransactionTtl);

        var redirectUri = BuildAbsoluteUri(context.Request, _options.Oidc.CallbackPath);
        return await oidcClient.BuildAuthorizeUrlAsync(redirectUri, state, nonce, pkce.CodeChallenge, ct);
    }

    public async Task<LoginCompletionResult> CompleteLoginAsync(
        HttpContext context,
        CallbackCompleteRequest request,
        CancellationToken ct)
    {
        var txCookie = cookieService.ReadTxId(context.Request);
        cookieService.ClearTxCookie(context.Response);

        if (!string.IsNullOrEmpty(request.Error))
        {
            if (!string.IsNullOrEmpty(request.State))
            {
                await txStore.ConsumeAsync(request.State, ct);
            }

            return new LoginCompletionResult(
                Success: false,
                RedirectTo: $"/sign-in?error={Uri.EscapeDataString(request.Error)}",
                Error: request.Error);
        }

        if (string.IsNullOrWhiteSpace(request.Code) || string.IsNullOrWhiteSpace(request.State))
        {
            return new LoginCompletionResult(false, "/sign-in?error=invalid_callback", "invalid_callback");
        }

        var transaction = await txStore.ConsumeAsync(request.State, ct);
        if (transaction is null)
        {
            return new LoginCompletionResult(false, "/sign-in?error=invalid_or_expired_state", "invalid_or_expired_state");
        }

        if (!BffCookieService.ConstantTimeEquals(transaction.TxId, txCookie))
        {
            logger.LogWarning("Rejected OAuth callback due to missing or mismatched transaction cookie (possible Login CSRF).");
            return new LoginCompletionResult(false, "/sign-in?error=login_csrf_detected", "login_csrf_detected");
        }

        var redirectUri = BuildAbsoluteUri(context.Request, _options.Oidc.CallbackPath);
        TokenSet tokens;
        IdTokenValidationResult idValidation;
        try
        {
            tokens = await oidcClient.ExchangeCodeAsync(request.Code, transaction.CodeVerifier, redirectUri, ct);
            if (string.IsNullOrEmpty(tokens.IdToken))
            {
                return new LoginCompletionResult(false, "/sign-in?error=missing_id_token", "missing_id_token");
            }

            idValidation = await oidcClient.ValidateIdTokenAsync(tokens.IdToken, transaction.Nonce, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OIDC code exchange or ID token validation failed.");
            return new LoginCompletionResult(false, "/sign-in?error=token_exchange_failed", "token_exchange_failed");
        }

        var now = timeProvider.GetUtcNow();
        // Always mint a brand-new sessionId (session fixation defense).
        var newSessionId = cookieService.GenerateOpaqueId();
        var publicSessionId = cookieService.GenerateOpaqueId();
        var slidingExpiresAt = now.Add(_options.AuthenticatedSlidingExpiration);
        var absoluteExpiresAt = now.Add(_options.AuthenticatedAbsoluteExpiration);
        var encryptedTokens = tokenProtector.Protect(tokens);

        string? guestUpgradeStatus = null;
        var authSession = new BffSession(
            SessionId: newSessionId,
            PublicSessionId: publicSessionId,
            Kind: SessionKind.Authenticated,
            GuestId: null,
            IdpSessionId: idValidation.SessionId,
            User: idValidation.Profile,
            EncryptedTokens: encryptedTokens,
            GuestData: new Dictionary<string, string>(StringComparer.Ordinal),
            CreatedAt: now,
            LastAccessedAt: now,
            SlidingExpiresAt: slidingExpiresAt,
            AbsoluteExpiresAt: absoluteExpiresAt);

        if (!string.IsNullOrEmpty(transaction.PreviousGuestSessionId))
        {
            var guestSession = await sessionStore.GetAsync(transaction.PreviousGuestSessionId, ct);
            if (guestSession is not null && guestSession.Kind == SessionKind.Guest)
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

            await sessionStore.DeleteAsync(transaction.PreviousGuestSessionId, ct);
        }

        authSession = authSession with { GuestUpgradeStatus = guestUpgradeStatus };
        await sessionStore.SetAsync(authSession, ct);
        await sessionStore.IndexIdpSessionAsync(idValidation.Profile.Subject, idValidation.SessionId, newSessionId, ct);

        cookieService.SetSessionCookie(context.Response, newSessionId, absoluteExpiresAt);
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

        var tokens = tokenProtector.Unprotect(session.EncryptedTokens);
        var now = timeProvider.GetUtcNow();
        if (now < tokens.AccessTokenExpiresAt - _options.RefreshSkew)
        {
            return new TokenAcquisitionResult(true, tokens.AccessToken, SessionExpired: false);
        }

        // Single-flight lock per session prevents concurrent refresh token reuse revocation.
        await using var _ = await refreshLock.AcquireAsync(session.SessionId, ct);

        var latestSession = await sessionStore.GetAsync(session.SessionId, ct);
        if (latestSession is null || string.IsNullOrEmpty(latestSession.EncryptedTokens))
        {
            cookieService.ClearSessionCookie(context.Response);
            return new TokenAcquisitionResult(false, null, SessionExpired: true);
        }

        var latestTokens = tokenProtector.Unprotect(latestSession.EncryptedTokens);
        now = timeProvider.GetUtcNow();
        if (now < latestTokens.AccessTokenExpiresAt - _options.RefreshSkew)
        {
            return new TokenAcquisitionResult(true, latestTokens.AccessToken, SessionExpired: false);
        }

        if (string.IsNullOrEmpty(latestTokens.RefreshToken))
        {
            await sessionStore.DeleteAsync(latestSession.SessionId, ct);
            cookieService.ClearSessionCookie(context.Response);
            return new TokenAcquisitionResult(false, null, SessionExpired: true);
        }

        var refreshed = await oidcClient.RefreshTokenAsync(latestTokens.RefreshToken, ct);
        if (refreshed is null)
        {
            await sessionStore.DeleteAsync(latestSession.SessionId, ct);
            cookieService.ClearSessionCookie(context.Response);
            return new TokenAcquisitionResult(false, null, SessionExpired: true);
        }

        var mergedTokens = refreshed with { IdToken = refreshed.IdToken ?? latestTokens.IdToken };
        var updatedSession = latestSession with
        {
            EncryptedTokens = tokenProtector.Protect(mergedTokens),
            LastAccessedAt = timeProvider.GetUtcNow(),
        };
        await sessionStore.SetAsync(updatedSession, ct);
        return new TokenAcquisitionResult(true, mergedTokens.AccessToken, SessionExpired: false);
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
            var tokens = tokenProtector.Unprotect(session.EncryptedTokens);
            if (!string.IsNullOrEmpty(tokens.RefreshToken))
            {
                await oidcClient.RevokeRefreshTokenAsync(tokens.RefreshToken, ct);
            }

            var postLogoutUri = BuildAbsoluteUri(context.Request, _options.PostLogoutRedirectPath);
            endSessionUrl = await oidcClient.BuildEndSessionUrlAsync(tokens.IdToken, postLogoutUri, ct);
        }

        await sessionStore.DeleteAsync(session.SessionId, ct);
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

            var sessionIds = await sessionStore.FindByIdpSessionAsync(result.Subject, result.SessionId, ct);
            foreach (var sessionId in sessionIds)
            {
                await sessionStore.DeleteAsync(sessionId, ct);
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Rejected invalid back-channel logout token.");
            return false;
        }
    }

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
            || trimmed.Contains('\r')
            || trimmed.Contains('\n'))
        {
            return "/";
        }

        return Uri.TryCreate(trimmed, UriKind.Relative, out _) ? trimmed : "/";
    }

    private static string BuildAbsoluteUri(HttpRequest request, string relativePath)
    {
        var normalized = relativePath.StartsWith('/') ? relativePath : $"/{relativePath}";
        return $"{request.Scheme}://{request.Host}{normalized}";
    }
}
