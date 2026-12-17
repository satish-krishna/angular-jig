using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BffHost.Configuration;
using BffHost.Sessions;
using BffHost.Tests.TestInfrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace BffHost.Tests;

[Trait("Category", "SecurityInvariant")]
public sealed class SecurityInvariantTests : IAsyncLifetime
{
    private DownstreamEchoServer _downstream = null!;

    public async Task InitializeAsync()
    {
        _downstream = await DownstreamEchoServer.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _downstream.DisposeAsync();
    }

    [Fact]
    public async Task AnonymousSessionRead_NeverAllocatesCookieOrSession_AndAdvertisesGuestPolicy()
    {
        using var lazyFactory = new BffTestAppFactory(_downstream.BaseUrl, GuestSessionMode.Lazy);
        using var lazyClient = lazyFactory.CreateHttpsClient();

        using var lazyRes = await lazyClient.SendAsync(CreateUiGet("/bff/session"));
        Assert.Equal(HttpStatusCode.OK, lazyRes.StatusCode);
        Assert.False(lazyRes.Headers.Contains("Set-Cookie"));
        AssertSecurityHeaders(lazyRes, isCallback: false, isApiOrBff: true);

        var lazyPayload = await lazyRes.Content.ReadFromJsonAsync<SessionResponseDto>();
        Assert.NotNull(lazyPayload);
        Assert.Equal("anonymous", lazyPayload.Kind);
        Assert.Equal("lazy", lazyPayload.GuestPolicy.Mode);
        Assert.Null(lazyPayload.PublicSessionId);

        using var eagerFactory = new BffTestAppFactory(_downstream.BaseUrl, GuestSessionMode.Eager);
        using var eagerClient = eagerFactory.CreateHttpsClient();

        using var eagerRes = await eagerClient.SendAsync(CreateUiGet("/bff/session"));
        Assert.Equal(HttpStatusCode.OK, eagerRes.StatusCode);
        Assert.False(eagerRes.Headers.Contains("Set-Cookie"));

        var eagerPayload = await eagerRes.Content.ReadFromJsonAsync<SessionResponseDto>();
        Assert.NotNull(eagerPayload);
        Assert.Equal("anonymous", eagerPayload.Kind);
        Assert.Equal("eager", eagerPayload.GuestPolicy.Mode);
    }

    [Fact]
    public async Task AllEmittedCookies_AreStrictlyHardened_HostPrefix_HttpOnly_Secure_SameSiteStrict_PathRoot()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        // 1. Guest mint cookie
        using var guestRes = await client.SendAsync(CreateUiPost("/bff/guest"));
        Assert.Equal(HttpStatusCode.Created, guestRes.StatusCode);
        AssertAllSetCookiesStrictlyHardened(guestRes);
        var guestCookie = ExtractCookieValue(guestRes, "__Host-bff_session");

        // 2. Login start transaction cookie
        using var loginRes = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/recruit", guestCookie));
        Assert.Equal(HttpStatusCode.Redirect, loginRes.StatusCode);
        AssertAllSetCookiesStrictlyHardened(loginRes);
        var txCookie = ExtractCookieValue(loginRes, "__Host-bff_tx");

        // 3. Callback complete rotated session cookie + cleared tx cookie
        var authorizeUri = loginRes.Headers.Location!;
        var state = QueryHelpers.ParseQuery(authorizeUri.Query)["state"].ToString();
        var code = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authorizeUri);

        using var completeRes = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code, state, null, null),
            cookies: [$"__Host-bff_tx={txCookie}"]));
        Assert.Equal(HttpStatusCode.OK, completeRes.StatusCode);
        AssertAllSetCookiesStrictlyHardened(completeRes);
        var authCookie = ExtractCookieValue(completeRes, "__Host-bff_session");

        // 4. Logout clear cookie
        using var logoutRes = await client.SendAsync(CreateUiPost(
            "/bff/logout",
            cookies: [$"__Host-bff_session={authCookie}"]));
        Assert.Equal(HttpStatusCode.OK, logoutRes.StatusCode);
        AssertAllSetCookiesStrictlyHardened(logoutRes);
    }

    [Fact]
    public async Task UiOnlyEnforcement_BlocksMissingCsrf_CrossOrigin_Subdomain_AddressBar_AndWrongOrigin()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        // Missing X-CSRF on GET /bff/session -> 403
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/bff/session"))
        {
            req.Headers.Add("Sec-Fetch-Site", "same-origin");
            req.Headers.Add("Sec-Fetch-Mode", "cors");
            req.Headers.Add("Sec-Fetch-Dest", "empty");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.False(res.Headers.Contains("Access-Control-Allow-Origin"));
        }

        // Cross-site Fetch Metadata on GET /api/public/ping -> 403
        using (var req = CreateUiGet("/api/public/ping"))
        {
            req.Headers.Remove("Sec-Fetch-Site");
            req.Headers.Add("Sec-Fetch-Site", "cross-site");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // Sibling subdomain (same-site, not same-origin) -> 403
        using (var req = CreateUiGet("/bff/session"))
        {
            req.Headers.Remove("Sec-Fetch-Site");
            req.Headers.Add("Sec-Fetch-Site", "same-site");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // Direct address-bar navigation (Sec-Fetch-Dest: document) -> 403
        using (var req = CreateUiGet("/bff/session"))
        {
            req.Headers.Remove("Sec-Fetch-Dest");
            req.Headers.Add("Sec-Fetch-Dest", "document");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // Missing Sec-Fetch-* headers under FailClosed -> 403
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/bff/session"))
        {
            req.Headers.Add("X-CSRF", "1");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // Wrong Origin on POST /bff/guest -> 403
        using (var req = CreateUiPost("/bff/guest"))
        {
            req.Headers.Remove("Origin");
            req.Headers.Add("Origin", "https://evil.example");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // Cross-site login bounce to GET /bff/login -> 403
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/bff/login"))
        {
            req.Headers.Add("Sec-Fetch-Site", "cross-site");
            req.Headers.Add("Sec-Fetch-Mode", "navigate");
            req.Headers.Add("Sec-Fetch-Dest", "document");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }
    }

    [Fact]
    public async Task CallbackTrampoline_AllowsCrossSiteArrivalWithoutConsumingTx_AndEnforcesStrictHeaders()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        using var callbackReq = new HttpRequestMessage(HttpMethod.Get, "/bff/callback?code=abc&state=xyz");
        callbackReq.Headers.Add("Sec-Fetch-Site", "cross-site");
        callbackReq.Headers.Add("Sec-Fetch-Mode", "navigate");
        callbackReq.Headers.Add("Sec-Fetch-Dest", "document");

        using var callbackRes = await client.SendAsync(callbackReq);
        Assert.Equal(HttpStatusCode.OK, callbackRes.StatusCode);
        AssertSecurityHeaders(callbackRes, isCallback: true, isApiOrBff: true);
        Assert.False(callbackRes.Headers.Contains("Set-Cookie"));

        var html = await callbackRes.Content.ReadAsStringAsync();
        Assert.Contains("/bff/callback.js", html, StringComparison.Ordinal);

        // /bff/callback.js allows same-origin script, blocks cross-site script
        using var goodScriptReq = new HttpRequestMessage(HttpMethod.Get, "/bff/callback.js");
        goodScriptReq.Headers.Add("Sec-Fetch-Site", "same-origin");
        goodScriptReq.Headers.Add("Sec-Fetch-Dest", "script");
        using var goodScriptRes = await client.SendAsync(goodScriptReq);
        Assert.Equal(HttpStatusCode.OK, goodScriptRes.StatusCode);

        using var badScriptReq = new HttpRequestMessage(HttpMethod.Get, "/bff/callback.js");
        badScriptReq.Headers.Add("Sec-Fetch-Site", "cross-site");
        badScriptReq.Headers.Add("Sec-Fetch-Dest", "script");
        using var badScriptRes = await client.SendAsync(badScriptReq);
        Assert.Equal(HttpStatusCode.Forbidden, badScriptRes.StatusCode);
    }

    [Fact]
    public async Task InteractivePkceLogin_ZeroTokensInBrowser_RotatesGuestSession_InvokesUpgradeHook_AndPreventsDowngrade()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        // Start as Guest
        using var guestRes = await client.SendAsync(CreateUiPost("/bff/guest"));
        Assert.Equal(HttpStatusCode.Created, guestRes.StatusCode);
        var guestSessionDto = await guestRes.Content.ReadFromJsonAsync<SessionResponseDto>();
        var oldGuestCookie = ExtractCookieValue(guestRes, "__Host-bff_session");
        Assert.NotNull(guestSessionDto?.GuestId);

        // Start interactive PKCE login while carrying Guest cookie
        using var loginRes = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/recruit", oldGuestCookie));
        Assert.Equal(HttpStatusCode.Redirect, loginRes.StatusCode);
        var authorizeUri = loginRes.Headers.Location!;
        var authQuery = QueryHelpers.ParseQuery(authorizeUri.Query);
        Assert.Equal("S256", authQuery["code_challenge_method"].ToString());
        Assert.False(string.IsNullOrEmpty(authQuery["code_challenge"].ToString()));
        var txCookie = ExtractCookieValue(loginRes, "__Host-bff_tx");

        var state = authQuery["state"].ToString();
        var code = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authorizeUri, subject: "hero-sub-7", sid: "sid-7");

        // Complete via same-origin trampoline POST
        using var completeRes = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code, state, null, null),
            cookies: [$"__Host-bff_tx={txCookie}"]));
        Assert.Equal(HttpStatusCode.OK, completeRes.StatusCode);

        var completeRaw = await completeRes.Content.ReadAsStringAsync();
        AssertZeroTokenLeakage(completeRaw, completeRes);
        var completeDto = JsonSerializer.Deserialize<CallbackCompleteResponse>(completeRaw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.Equal("/recruit", completeDto?.RedirectTo);

        var newAuthCookie = ExtractCookieValue(completeRes, "__Host-bff_session");
        Assert.NotEqual(oldGuestCookie, newAuthCookie);

        // Guest upgrade hook invoked once
        var upgrade = Assert.Single(factory.UpgradeHandler.Upgrades);
        Assert.Equal(guestSessionDto!.GuestId, upgrade.GuestId);
        Assert.Equal("hero-sub-7", upgrade.Subject);

        // Old guest cookie is permanently dead (session fixation prevention)
        using var staleRes = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={oldGuestCookie}"]));
        var staleDto = await staleRes.Content.ReadFromJsonAsync<SessionResponseDto>();
        Assert.Equal("anonymous", staleDto?.Kind);

        // New authenticated cookie returns user profile with zero tokens leaked
        using var sessionRes = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={newAuthCookie}"]));
        var sessionRaw = await sessionRes.Content.ReadAsStringAsync();
        AssertZeroTokenLeakage(sessionRaw, sessionRes);
        var sessionDto = JsonSerializer.Deserialize<SessionResponseDto>(sessionRaw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.Equal("authenticated", sessionDto?.Kind);
        Assert.Equal("hero-sub-7", sessionDto?.User?.Subject);
        Assert.Equal("succeeded", sessionDto?.GuestUpgradeStatus);

        // Authenticated user posting to /bff/guest gets 409 Conflict (no silent downgrade)
        using var downgradeRes = await client.SendAsync(CreateUiPost("/bff/guest", cookies: [$"__Host-bff_session={newAuthCookie}"]));
        Assert.Equal(HttpStatusCode.Conflict, downgradeRes.StatusCode);
    }

    [Fact]
    public async Task LoginSecurity_RejectsLoginCsrf_Replay_PkceMismatch_AndOpenRedirects()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        // 1. Login CSRF: missing or wrong __Host-bff_tx cookie
        using var login1 = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=https://evil.example/steal"));
        var authUri1 = login1.Headers.Location!;
        var state1 = QueryHelpers.ParseQuery(authUri1.Query)["state"].ToString();
        var code1 = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authUri1);

        using var csrfAttempt = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code1, state1, null, null),
            cookies: ["__Host-bff_tx=wrong_tx_cookie"]));
        Assert.Equal(HttpStatusCode.BadRequest, csrfAttempt.StatusCode);
        var csrfBody = await csrfAttempt.Content.ReadAsStringAsync();
        Assert.Contains("login_csrf_detected", csrfBody, StringComparison.Ordinal);
        Assert.DoesNotContain("__Host-bff_session=", string.Join(';', csrfAttempt.Headers.TryGetValues("Set-Cookie", out var sc) ? sc : []));

        // 2. Replay of consumed state fails
        using var replayAttempt = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code1, state1, null, null),
            cookies: [$"__Host-bff_tx={ExtractCookieValue(login1, "__Host-bff_tx")}"]));
        Assert.Equal(HttpStatusCode.BadRequest, replayAttempt.StatusCode);
        Assert.Contains("invalid_or_expired_state", await replayAttempt.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 3. PKCE mismatch rejected by IdP -> 400 token_exchange_failed
        using var login2 = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=//evil.example"));
        var authUri2 = login2.Headers.Location!;
        var state2 = QueryHelpers.ParseQuery(authUri2.Query)["state"].ToString();
        var badPkceCode = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authUri2, overrideChallenge: "tampered_challenge");

        using var pkceRes = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(badPkceCode, state2, null, null),
            cookies: [$"__Host-bff_tx={ExtractCookieValue(login2, "__Host-bff_tx")}"]));
        Assert.Equal(HttpStatusCode.BadRequest, pkceRes.StatusCode);
        Assert.Contains("token_exchange_failed", await pkceRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 4. Open redirect normalization verified on successful login
        using var login3 = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=https://evil.example/phish"));
        var authUri3 = login3.Headers.Location!;
        var state3 = QueryHelpers.ParseQuery(authUri3.Query)["state"].ToString();
        var goodCode = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authUri3);

        using var okRes = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(goodCode, state3, null, null),
            cookies: [$"__Host-bff_tx={ExtractCookieValue(login3, "__Host-bff_tx")}"]));
        Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
        var okDto = await okRes.Content.ReadFromJsonAsync<CallbackCompleteResponse>();
        Assert.Equal("/", okDto?.RedirectTo);
    }

    [Fact]
    public async Task ConcurrentApiCalls_DuringTokenExpiry_TriggerExactlyOneRefresh_AndFailureClearsSession()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        factory.OidcHandler.AccessTokenLifetimeSeconds = 120;
        factory.OidcHandler.RefreshDelay = TimeSpan.FromMilliseconds(120);
        using var client = factory.CreateHttpsClient();

        var authCookie = await PerformLoginAsync(factory, client);

        // Advance clock into the 60s refresh skew window
        factory.Clock.Advance(TimeSpan.FromSeconds(80));

        // Fire 10 parallel requests that all hit an expiring access_token simultaneously
        var tasks = Enumerable.Range(0, 10)
            .Select(_ => client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-bff_session={authCookie}"])))
            .ToArray();

        var responses = await Task.WhenAll(tasks);
        var jwtHandler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler { MapInboundClaims = false };
        var validationParams = factory.OidcHandler.CreateAccessTokenValidationParameters();

        foreach (var res in responses)
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var json = await res.Content.ReadFromJsonAsync<JsonElement>();
            var bearerHeader = json.GetProperty("authorization").GetString()!;
            Assert.StartsWith("Bearer eyJ", bearerHeader);
            var principal = jwtHandler.ValidateToken(bearerHeader["Bearer ".Length..], validationParams, out _);
            Assert.StartsWith("refreshed_access_token_", principal.FindFirst("jti")?.Value);
            res.Dispose();
        }

        // Single-flight guarantee: exactly ONE refresh token exchange occurred
        Assert.Equal(1, factory.OidcHandler.RefreshCallCount);

        // Terminal refresh failure clears session cookie and returns 401 JSON
        factory.OidcHandler.FailNextRefresh = true;
        factory.Clock.Advance(TimeSpan.FromSeconds(80));

        using var expiredRes = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-bff_session={authCookie}"]));
        Assert.Equal(HttpStatusCode.Unauthorized, expiredRes.StatusCode);
        var expiredBody = await expiredRes.Content.ReadAsStringAsync();
        Assert.Contains("session_expired", expiredBody, StringComparison.Ordinal);
        AssertAllSetCookiesStrictlyHardened(expiredRes);

        using var afterExpiry = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={authCookie}"]));
        var dto = await afterExpiry.Content.ReadFromJsonAsync<SessionResponseDto>();
        Assert.Equal("anonymous", dto?.Kind);
    }

    [Fact]
    public async Task DownstreamProxy_StripsCookiesAndSpoofedHeaders_ForwardsVerifiedUserClaims_AndSupportsLazyGuestAutoCreate()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl, GuestSessionMode.Lazy, autoCreateOnApiWrite: true);
        using var client = factory.CreateHttpsClient();

        // 1. Lazy AutoCreateOnApiWrite mints guest session on POST /api/guest/notes and forwards signed Guest JWT
        using var guestWriteReq = CreateUiPost("/api/guest/notes", new { text = "guest note" });
        guestWriteReq.Headers.TryAddWithoutValidation("Authorization", "Bearer spoofed_token");
        guestWriteReq.Headers.TryAddWithoutValidation("X-Bff-Session-Kind", "authenticated");
        guestWriteReq.Headers.TryAddWithoutValidation("X-Guest-Spoofed", "evil");

        using var guestWriteRes = await client.SendAsync(guestWriteReq);
        Assert.Equal(HttpStatusCode.OK, guestWriteRes.StatusCode);
        AssertAllSetCookiesStrictlyHardened(guestWriteRes);
        var guestCookie = ExtractCookieValue(guestWriteRes, "__Host-bff_session");

        var echo = await guestWriteRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(echo.GetProperty("hasCookie").GetBoolean());
        Assert.False(echo.GetProperty("spoofedHeaderPresent").GetBoolean());
        Assert.Equal("guest", echo.GetProperty("sessionKind").GetString());
        Assert.StartsWith("guest_", echo.GetProperty("guestId").GetString());
        var bearer = echo.GetProperty("authorization").GetString();
        Assert.StartsWith("Bearer eyJ", bearer); // Signed BFF Guest JWT, NOT spoofed_token

        // 2. Guest calling AuthenticatedOnly route (/api/admin/secrets) gets 401 JSON (never 302)
        using var adminRes = await client.SendAsync(CreateUiGet("/api/admin/secrets", cookies: [$"__Host-bff_session={guestCookie}"]));
        Assert.Equal(HttpStatusCode.Unauthorized, adminRes.StatusCode);
        var adminBody = await adminRes.Content.ReadAsStringAsync();
        Assert.Contains("authentication_required", adminBody, StringComparison.Ordinal);
        Assert.Contains("\"sessionKind\":\"guest\"", adminBody, StringComparison.Ordinal);

        // 3. Authenticated user calling /api/ops/assets gets real signed IdP access_token with user claims (sub, tenant_id, role, scope)
        var authCookie = await PerformLoginAsync(factory, client, subject: "asset-owner-99", sid: "sid-99");
        using var authAssetReq = CreateUiGet("/api/ops/assets", cookies: [$"__Host-bff_session={authCookie}"]);
        authAssetReq.Headers.TryAddWithoutValidation("Authorization", "Bearer client_spoof");
        using var authAssetRes = await client.SendAsync(authAssetReq);
        Assert.Equal(HttpStatusCode.OK, authAssetRes.StatusCode);

        var authEcho = await authAssetRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(authEcho.GetProperty("hasCookie").GetBoolean());
        Assert.Equal("authenticated", authEcho.GetProperty("sessionKind").GetString());

        var forwardedBearer = authEcho.GetProperty("authorization").GetString()!;
        Assert.StartsWith("Bearer eyJ", forwardedBearer);
        var jwtHandler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler { MapInboundClaims = false };
        var principal = jwtHandler.ValidateToken(
            forwardedBearer["Bearer ".Length..],
            factory.OidcHandler.CreateAccessTokenValidationParameters(),
            out _);

        Assert.Equal("asset-owner-99", principal.FindFirst("sub")?.Value);
        Assert.Equal("tenant-alpha", principal.FindFirst("tenant_id")?.Value);
        Assert.Equal("commander", principal.FindFirst("role")?.Value);
        Assert.Contains("assets.read", principal.FindFirst("scope")?.Value ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logout_RevokesRefreshToken_AndBackchannelLogoutInvalidatesMatchingSession()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        // 1. Interactive logout revokes refresh token and returns endSessionUrl
        var authCookie1 = await PerformLoginAsync(factory, client, subject: "sub-logout-1", sid: "sid-logout-1");
        using var logoutRes = await client.SendAsync(CreateUiPost("/bff/logout", cookies: [$"__Host-bff_session={authCookie1}"]));
        Assert.Equal(HttpStatusCode.OK, logoutRes.StatusCode);
        var logoutDto = await logoutRes.Content.ReadFromJsonAsync<LogoutResponse>();
        Assert.NotNull(logoutDto?.EndSessionUrl);
        Assert.Contains("/endsession", logoutDto.EndSessionUrl, StringComparison.Ordinal);
        Assert.NotEmpty(factory.OidcHandler.RevokedTokens);

        using var afterLogout = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={authCookie1}"]));
        Assert.Equal("anonymous", (await afterLogout.Content.ReadFromJsonAsync<SessionResponseDto>())?.Kind);

        // 2. Back-channel logout rejects token with forbidden nonce, accepts valid signed logout_token
        var authCookie2 = await PerformLoginAsync(factory, client, subject: "sub-bc-2", sid: "sid-bc-2");

        var invalidLogoutToken = factory.OidcHandler.CreateBackchannelLogoutToken("sub-bc-2", "sid-bc-2", includeForbiddenNonce: true);
        using var badBcRes = await client.PostAsync("/bff/backchannel-logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["logout_token"] = invalidLogoutToken,
        }));
        Assert.Equal(HttpStatusCode.BadRequest, badBcRes.StatusCode);

        var validLogoutToken = factory.OidcHandler.CreateBackchannelLogoutToken("sub-bc-2", "sid-bc-2", includeForbiddenNonce: false);
        using var goodBcRes = await client.PostAsync("/bff/backchannel-logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["logout_token"] = validLogoutToken,
        }));
        Assert.Equal(HttpStatusCode.OK, goodBcRes.StatusCode);

        using var afterBc = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={authCookie2}"]));
        Assert.Equal("anonymous", (await afterBc.Content.ReadFromJsonAsync<SessionResponseDto>())?.Kind);
    }

    private static async Task<string> PerformLoginAsync(
        BffTestAppFactory factory,
        HttpClient client,
        string subject = "user-42",
        string sid = "idp-sid-1")
    {
        using var loginRes = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/dashboard"));
        var authorizeUri = loginRes.Headers.Location!;
        var state = QueryHelpers.ParseQuery(authorizeUri.Query)["state"].ToString();
        var txCookie = ExtractCookieValue(loginRes, "__Host-bff_tx");
        var code = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authorizeUri, subject: subject, sid: sid);

        using var completeRes = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code, state, null, null),
            cookies: [$"__Host-bff_tx={txCookie}"]));
        Assert.Equal(HttpStatusCode.OK, completeRes.StatusCode);
        return ExtractCookieValue(completeRes, "__Host-bff_session");
    }

    private static HttpRequestMessage CreateUiGet(string path, IEnumerable<string>? cookies = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("X-CSRF", "1");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Sec-Fetch-Mode", "cors");
        req.Headers.Add("Sec-Fetch-Dest", "empty");
        if (cookies is not null)
        {
            req.Headers.Add("Cookie", string.Join("; ", cookies));
        }

        return req;
    }

    private static HttpRequestMessage CreateUiPost(string path, object? body = null, IEnumerable<string>? cookies = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path);
        req.Headers.Add("X-CSRF", "1");
        req.Headers.Add("Origin", "https://app.test");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Sec-Fetch-Mode", "cors");
        req.Headers.Add("Sec-Fetch-Dest", "empty");
        if (body is not null)
        {
            req.Content = JsonContent.Create(body);
        }

        if (cookies is not null)
        {
            req.Headers.Add("Cookie", string.Join("; ", cookies));
        }

        return req;
    }

    private static HttpRequestMessage CreateLoginNavigation(string path, string? sessionCookie = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Sec-Fetch-Mode", "navigate");
        req.Headers.Add("Sec-Fetch-Dest", "document");
        if (!string.IsNullOrEmpty(sessionCookie))
        {
            req.Headers.Add("Cookie", $"__Host-bff_session={sessionCookie}");
        }

        return req;
    }

    private static string ExtractCookieValue(HttpResponseMessage response, string cookieName)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var setCookies));
        var prefix = $"{cookieName}=";
        var match = setCookies.First(c => c.StartsWith(prefix, StringComparison.Ordinal));
        var valueSegment = match[prefix.Length..].Split(';', 2)[0];
        return valueSegment;
    }

    private static void AssertAllSetCookiesStrictlyHardened(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var setCookies));
        foreach (var raw in setCookies)
        {
            Assert.StartsWith("__Host-", raw, StringComparison.Ordinal);
            var lower = raw.ToLowerInvariant();
            Assert.Contains("httponly", lower);
            Assert.Contains("secure", lower);
            Assert.Contains("samesite=strict", lower);
            Assert.Contains("path=/", lower);
            Assert.DoesNotContain("domain=", lower);
            Assert.DoesNotContain("samesite=lax", lower);
            Assert.DoesNotContain("samesite=none", lower);
        }
    }

    private static void AssertSecurityHeaders(HttpResponseMessage response, bool isCallback, bool isApiOrBff)
    {
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        if (isCallback)
        {
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
        }

        if (isApiOrBff)
        {
            Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void AssertZeroTokenLeakage(string body, HttpResponseMessage response)
    {
        Assert.DoesNotContain("user_access_token_", body, StringComparison.Ordinal);
        Assert.DoesNotContain("user_refresh_token_", body, StringComparison.Ordinal);
        Assert.DoesNotContain("refreshed_access_token_", body, StringComparison.Ordinal);
        Assert.DoesNotContain("accessToken", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("idToken", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("codeVerifier", body, StringComparison.OrdinalIgnoreCase);

        foreach (var header in response.Headers)
        {
            var joined = string.Join(',', header.Value);
            Assert.DoesNotContain("user_access_token_", joined, StringComparison.Ordinal);
            Assert.DoesNotContain("user_refresh_token_", joined, StringComparison.Ordinal);
        }
    }
}
