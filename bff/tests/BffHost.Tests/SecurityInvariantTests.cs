using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrictBff.AspNetCore.Configuration;
using StrictBff.AspNetCore.Sessions;
using BffHost.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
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
    public async Task AllEmittedCookies_AreStrictlyHardened_AndPerTransactionCookiesSupportMultiTabLogin()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        // Start two concurrent logins in two tabs -> distinct per-transaction cookie names!
        using var loginTab1 = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/missions"));
        using var loginTab2 = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/recruit"));

        Assert.Equal(HttpStatusCode.Redirect, loginTab1.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, loginTab2.StatusCode);
        AssertAllSetCookiesStrictlyHardened(loginTab1);
        AssertAllSetCookiesStrictlyHardened(loginTab2);

        var tx1 = ExtractTxCookie(loginTab1);
        var tx2 = ExtractTxCookie(loginTab2);
        Assert.NotEqual(tx1.Name, tx2.Name);

        // Complete Tab 1 while carrying BOTH tx cookies -> succeeds cleanly
        var authUri1 = loginTab1.Headers.Location!;
        var state1 = QueryHelpers.ParseQuery(authUri1.Query)["state"].ToString();
        var code1 = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authUri1, subject: "tab-1-user", sid: "sid-t1");

        using var complete1 = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code1, state1, null, null, InProcessOidcHandler.Issuer),
            cookies: [$"{tx1.Name}={tx1.Value}", $"{tx2.Name}={tx2.Value}"]));
        Assert.Equal(HttpStatusCode.OK, complete1.StatusCode);
        AssertAllSetCookiesStrictlyHardened(complete1);
        var authCookie1 = ExtractCookieValue(complete1, "__Host-bff_session");

        // Logout cookie is also strictly hardened
        using var logoutRes = await client.SendAsync(CreateUiPost(
            "/bff/logout",
            cookies: [$"__Host-bff_session={authCookie1}"]));
        Assert.Equal(HttpStatusCode.OK, logoutRes.StatusCode);
        AssertAllSetCookiesStrictlyHardened(logoutRes);
    }

    [Fact]
    public async Task UiOnlyEnforcement_PathNormalization_AndDuplicateCookieRejection_BlockBypassAttempts()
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

        // GET with mismatched Origin header -> 403 (v2 Origin-on-GET rule)
        using (var req = CreateUiGet("/bff/session"))
        {
            req.Headers.Add("Origin", "https://evil.example");
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // Cross-site Fetch Metadata -> 403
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

        // Duplicate __Host-bff_session cookie rejected before routing -> 400
        using (var req = CreateUiGet("/bff/session", cookies: ["__Host-bff_session=one", "__Host-bff_session=two"]))
        {
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Contains("duplicate_bff_cookie", await res.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Double slash via HttpClient -> 400
        using (var req = CreateUiGet("/api//public/ping"))
        {
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Contains("invalid_request_path", await res.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Raw wire targets (%2f, %5c, %2e%2e) sent without TestServer HttpClient URI decoding -> 400
        foreach (var rawTarget in new[] { "/api/public%2fping", "/api/public%5cping", "/bff/%2e%2e/api/admin" })
        {
            var rawCtx = await factory.Server.SendAsync(ctx =>
            {
                ctx.Request.Method = "GET";
                ctx.Request.Scheme = "https";
                ctx.Request.Host = new Microsoft.AspNetCore.Http.HostString("app.test");
                ctx.Request.Path = "/bff/session";
                ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget = rawTarget;
                ctx.Request.Headers["X-CSRF"] = "1";
                ctx.Request.Headers["Sec-Fetch-Site"] = "same-origin";
                ctx.Request.Headers["Sec-Fetch-Mode"] = "cors";
                ctx.Request.Headers["Sec-Fetch-Dest"] = "empty";
            });
            Assert.Equal(400, rawCtx.Response.StatusCode);
        }
    }

    [Fact]
    public async Task CallbackTrampoline_AllowsCrossSiteArrival_EnforcesStrictHeaders_AndPerformsOriginCheck()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        using var callbackReq = new HttpRequestMessage(HttpMethod.Get, "/bff/callback?code=abc&state=xyz&error=%3Cscript%3E");
        callbackReq.Headers.Add("Sec-Fetch-Site", "cross-site");
        callbackReq.Headers.Add("Sec-Fetch-Mode", "navigate");
        callbackReq.Headers.Add("Sec-Fetch-Dest", "document");

        using var callbackRes = await client.SendAsync(callbackReq);
        Assert.Equal(HttpStatusCode.OK, callbackRes.StatusCode);
        AssertSecurityHeaders(callbackRes, isCallback: true, isApiOrBff: true);
        Assert.False(callbackRes.Headers.Contains("Set-Cookie"));

        var html = await callbackRes.Content.ReadAsStringAsync();
        Assert.Contains("/bff/callback.js", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", html, StringComparison.Ordinal); // Zero query params reflected into DOM

        using var goodScriptReq = new HttpRequestMessage(HttpMethod.Get, "/bff/callback.js");
        goodScriptReq.Headers.Add("Sec-Fetch-Site", "same-origin");
        goodScriptReq.Headers.Add("Sec-Fetch-Dest", "script");
        using var goodScriptRes = await client.SendAsync(goodScriptReq);
        Assert.Equal(HttpStatusCode.OK, goodScriptRes.StatusCode);
        Assert.Contains("window.location.origin", await goodScriptRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var badScriptReq = new HttpRequestMessage(HttpMethod.Get, "/bff/callback.js");
        badScriptReq.Headers.Add("Sec-Fetch-Site", "cross-site");
        badScriptReq.Headers.Add("Sec-Fetch-Dest", "script");
        using var badScriptRes = await client.SendAsync(badScriptReq);
        Assert.Equal(HttpStatusCode.Forbidden, badScriptRes.StatusCode);
    }

    [Fact]
    public async Task InteractivePkceLogin_RotatesSession_ReChecksGuestCookieOnUpgrade_AndRotatesOnReLoginWithoutCrossUserMerge()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        // 1. Start as Guest
        using var guestRes = await client.SendAsync(CreateUiPost("/bff/guest"));
        Assert.Equal(HttpStatusCode.Created, guestRes.StatusCode);
        var guestSessionDto = await guestRes.Content.ReadFromJsonAsync<SessionResponseDto>();
        var oldGuestCookie = ExtractCookieValue(guestRes, "__Host-bff_session");

        // 2. Start PKCE login while carrying Guest cookie
        using var loginRes = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/recruit", oldGuestCookie));
        var authorizeUri = loginRes.Headers.Location!;
        var tx = ExtractTxCookie(loginRes);
        var state = QueryHelpers.ParseQuery(authorizeUri.Query)["state"].ToString();
        var code = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authorizeUri, subject: "hero-sub-7", sid: "sid-7");

        // Complete carrying BOTH matching tx cookie AND matching current guest cookie -> upgrade succeeds!
        using var completeRes = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code, state, null, null, InProcessOidcHandler.Issuer),
            cookies: [$"{tx.Name}={tx.Value}", $"__Host-bff_session={oldGuestCookie}"]));
        Assert.Equal(HttpStatusCode.OK, completeRes.StatusCode);
        AssertZeroTokenLeakage(await completeRes.Content.ReadAsStringAsync(), completeRes);

        var authCookie1 = ExtractCookieValue(completeRes, "__Host-bff_session");
        Assert.NotEqual(oldGuestCookie, authCookie1);
        var upgrade = Assert.Single(factory.UpgradeHandler.Upgrades);
        Assert.Equal(guestSessionDto!.GuestId, upgrade.GuestId);
        Assert.Equal("hero-sub-7", upgrade.Subject);

        // Old guest cookie is dead
        using var staleRes = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={oldGuestCookie}"]));
        Assert.Equal("anonymous", (await staleRes.Content.ReadFromJsonAsync<SessionResponseDto>())?.Kind);

        // Authenticated user posting to /bff/guest gets 409 Conflict
        using var downgradeRes = await client.SendAsync(CreateUiPost("/bff/guest", cookies: [$"__Host-bff_session={authCookie1}"]));
        Assert.Equal(HttpStatusCode.Conflict, downgradeRes.StatusCode);

        // 3. Re-login while already authenticated -> rotates sessionId, deletes authCookie1, ZERO cross-user merge
        using var reloginRes = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/dashboard", authCookie1));
        var reloginUri = reloginRes.Headers.Location!;
        var reloginTx = ExtractTxCookie(reloginRes);
        var reloginState = QueryHelpers.ParseQuery(reloginUri.Query)["state"].ToString();
        var reloginCode = factory.OidcHandler.IssueCodeForAuthorizeRedirect(reloginUri, subject: "hero-sub-8", sid: "sid-8");

        using var reloginComplete = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(reloginCode, reloginState, null, null, InProcessOidcHandler.Issuer),
            cookies: [$"{reloginTx.Name}={reloginTx.Value}", $"__Host-bff_session={authCookie1}"]));
        Assert.Equal(HttpStatusCode.OK, reloginComplete.StatusCode);
        var authCookie2 = ExtractCookieValue(reloginComplete, "__Host-bff_session");
        Assert.NotEqual(authCookie1, authCookie2);
        Assert.Single(factory.UpgradeHandler.Upgrades); // No merge occurred between user 7 and user 8

        using var deadAuth1 = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={authCookie1}"]));
        Assert.Equal("anonymous", (await deadAuth1.Content.ReadFromJsonAsync<SessionResponseDto>())?.Kind);

        // 4. Guest upgrade skips merge if guest cookie changed/missing at completion time
        using var guest2Res = await client.SendAsync(CreateUiPost("/bff/guest"));
        var guest2Cookie = ExtractCookieValue(guest2Res, "__Host-bff_session");
        using var loginG2 = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/dashboard", guest2Cookie));
        var g2Uri = loginG2.Headers.Location!;
        var g2Tx = ExtractTxCookie(loginG2);
        var g2State = QueryHelpers.ParseQuery(g2Uri.Query)["state"].ToString();
        var g2Code = factory.OidcHandler.IssueCodeForAuthorizeRedirect(g2Uri, subject: "hero-sub-9", sid: "sid-9");

        // Omit guest2Cookie on completion -> login succeeds, merge skipped!
        using var g2Complete = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(g2Code, g2State, null, null, InProcessOidcHandler.Issuer),
            cookies: [$"{g2Tx.Name}={g2Tx.Value}"]));
        Assert.Equal(HttpStatusCode.OK, g2Complete.StatusCode);
        var g2AuthCookie = ExtractCookieValue(g2Complete, "__Host-bff_session");

        using var g2Session = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={g2AuthCookie}"]));
        var g2Dto = await g2Session.Content.ReadFromJsonAsync<SessionResponseDto>();
        Assert.Equal("skipped_cookie_mismatch", g2Dto?.GuestUpgradeStatus);
        Assert.Single(factory.UpgradeHandler.Upgrades); // Still only the first valid upgrade!
    }

    [Fact]
    public async Task LoginSecurity_RejectsLoginCsrf_Replay_PkceMismatch_IssuerMismatch_AndEncodedOpenRedirects()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        // 1. Login CSRF: wrong per-transaction cookie
        using var login1 = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=https://evil.example/steal"));
        var authUri1 = login1.Headers.Location!;
        var tx1 = ExtractTxCookie(login1);
        var state1 = QueryHelpers.ParseQuery(authUri1.Query)["state"].ToString();
        var code1 = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authUri1);

        using var csrfAttempt = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code1, state1, null, null, InProcessOidcHandler.Issuer),
            cookies: [$"{tx1.Name}=wrong_tx_value"]));
        Assert.Equal(HttpStatusCode.BadRequest, csrfAttempt.StatusCode);
        Assert.Contains("login_csrf_detected", await csrfAttempt.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 2. Replay of consumed state fails
        using var replayAttempt = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code1, state1, null, null, InProcessOidcHandler.Issuer),
            cookies: [$"{tx1.Name}={tx1.Value}"]));
        Assert.Equal(HttpStatusCode.BadRequest, replayAttempt.StatusCode);
        Assert.Contains("invalid_or_expired_state", await replayAttempt.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 3. RFC 9207 issuer mismatch rejected
        using var loginIss = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/dashboard"));
        var issUri = loginIss.Headers.Location!;
        var issTx = ExtractTxCookie(loginIss);
        var issState = QueryHelpers.ParseQuery(issUri.Query)["state"].ToString();
        var issCode = factory.OidcHandler.IssueCodeForAuthorizeRedirect(issUri);

        using var badIssRes = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(issCode, issState, null, null, "https://wrong-idp.example"),
            cookies: [$"{issTx.Name}={issTx.Value}"]));
        Assert.Equal(HttpStatusCode.BadRequest, badIssRes.StatusCode);
        Assert.Contains("issuer_mismatch", await badIssRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 4. PKCE mismatch rejected
        using var login2 = await client.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/%5Cevil.example"));
        var authUri2 = login2.Headers.Location!;
        var tx2 = ExtractTxCookie(login2);
        var state2 = QueryHelpers.ParseQuery(authUri2.Query)["state"].ToString();
        var badPkceCode = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authUri2, overrideChallenge: "tampered_challenge");

        using var pkceRes = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(badPkceCode, state2, null, null),
            cookies: [$"{tx2.Name}={tx2.Value}"]));
        Assert.Equal(HttpStatusCode.BadRequest, pkceRes.StatusCode);
        Assert.Contains("token_exchange_failed", await pkceRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 5. Encoded backslash / control char returnUrl normalized to "/"
        Assert.Equal("/", SessionLifecycleService.NormalizeLocalReturnUrl("/%5Cevil.example"));
        Assert.Equal("/", SessionLifecycleService.NormalizeLocalReturnUrl("/ok%0Ainjected"));
        Assert.Equal("/", SessionLifecycleService.NormalizeLocalReturnUrl("/ok%09tab"));
        Assert.Equal("/missions?filter=active", SessionLifecycleService.NormalizeLocalReturnUrl("/missions?filter=active"));
    }

    [Fact]
    public async Task ConcurrentApiCalls_DuringTokenExpiry_TriggerExactlyOneRefresh_AndFailureClearsSession()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        factory.OidcHandler.AccessTokenLifetimeSeconds = 120;
        factory.OidcHandler.RefreshDelay = TimeSpan.FromMilliseconds(120);
        using var client = factory.CreateHttpsClient();

        var authCookie = await PerformLoginAsync(factory, client);
        factory.Clock.Advance(TimeSpan.FromSeconds(80));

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
            var principal = jwtHandler.ValidateToken(bearerHeader["Bearer ".Length..], validationParams, out _);
            Assert.StartsWith("refreshed_access_token_", principal.FindFirst("jti")?.Value);
            res.Dispose();
        }

        Assert.Equal(1, factory.OidcHandler.RefreshCallCount);

        factory.OidcHandler.FailNextRefresh = true;
        factory.Clock.Advance(TimeSpan.FromSeconds(80));

        using var expiredRes = await client.SendAsync(CreateUiGet("/api/ops/profile", cookies: [$"__Host-bff_session={authCookie}"]));
        Assert.Equal(HttpStatusCode.Unauthorized, expiredRes.StatusCode);
        Assert.Contains("session_expired", await expiredRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        AssertAllSetCookiesStrictlyHardened(expiredRes);
    }

    [Fact]
    public async Task DownstreamProxy_EnforcesBidirectionalHygiene_StripsOutboundSetCookie_ForwardsSignedJwtOnly()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl, GuestSessionMode.Lazy, autoCreateOnApiWrite: true);
        using var client = factory.CreateHttpsClient();

        // 1. Lazy AutoCreateOnApiWrite mints guest session, forwards signed Guest JWT (NO X-Bff-Guest-Id), strips Forwarded & outbound rogue Set-Cookie
        using var guestWriteReq = CreateUiPost("/api/guest/notes", new { text = "guest note" });
        guestWriteReq.Headers.TryAddWithoutValidation("Authorization", "Bearer spoofed_token");
        guestWriteReq.Headers.TryAddWithoutValidation("X-Bff-Session-Kind", "authenticated");
        guestWriteReq.Headers.TryAddWithoutValidation("X-Guest-Spoofed", "evil");
        guestWriteReq.Headers.TryAddWithoutValidation("Forwarded", "for=1.2.3.4");
        guestWriteReq.Headers.TryAddWithoutValidation("X-Forwarded-For", "1.2.3.4");

        using var guestWriteRes = await client.SendAsync(guestWriteReq);
        Assert.Equal(HttpStatusCode.OK, guestWriteRes.StatusCode);
        AssertAllSetCookiesStrictlyHardened(guestWriteRes);

        // Downstream's rogue Set-Cookie ("planted_by_downstream") MUST have been stripped!
        var emittedCookies = guestWriteRes.Headers.GetValues("Set-Cookie").ToList();
        Assert.DoesNotContain(emittedCookies, c => c.Contains("planted_by_downstream", StringComparison.Ordinal));
        var guestCookie = ExtractCookieValue(guestWriteRes, "__Host-bff_session");

        var echo = await guestWriteRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(echo.GetProperty("hasCookie").GetBoolean());
        Assert.False(echo.GetProperty("spoofedHeaderPresent").GetBoolean());
        Assert.False(echo.GetProperty("hasGuestIdHeader").GetBoolean()); // No unsigned X-Bff-Guest-Id header!
        Assert.False(echo.GetProperty("hasForwardedHeader").GetBoolean()); // Forwarded stripped!
        Assert.Equal("guest", echo.GetProperty("sessionKind").GetString());
        Assert.StartsWith("Bearer eyJ", echo.GetProperty("authorization").GetString());

        // 2. Guest calling AuthenticatedOnly route gets 401 JSON
        using var adminRes = await client.SendAsync(CreateUiGet("/api/admin/secrets", cookies: [$"__Host-bff_session={guestCookie}"]));
        Assert.Equal(HttpStatusCode.Unauthorized, adminRes.StatusCode);

        // 3. Authenticated user calling /api/ops/assets gets signed IdP JWT with user claims, and rogue Set-Cookie is stripped!
        var authCookie = await PerformLoginAsync(factory, client, subject: "asset-owner-99", sid: "sid-99");
        using var authAssetReq = CreateUiGet("/api/ops/assets", cookies: [$"__Host-bff_session={authCookie}"]);
        using var authAssetRes = await client.SendAsync(authAssetReq);
        Assert.Equal(HttpStatusCode.OK, authAssetRes.StatusCode);
        Assert.False(authAssetRes.Headers.Contains("Set-Cookie")); // Downstream Set-Cookie completely stripped

        var authEcho = await authAssetRes.Content.ReadFromJsonAsync<JsonElement>();
        var forwardedBearer = authEcho.GetProperty("authorization").GetString()!;
        var jwtHandler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler { MapInboundClaims = false };
        var principal = jwtHandler.ValidateToken(
            forwardedBearer["Bearer ".Length..],
            factory.OidcHandler.CreateAccessTokenValidationParameters(),
            out _);

        Assert.Equal("asset-owner-99", principal.FindFirst("sub")?.Value);
        Assert.Equal("tenant-alpha", principal.FindFirst("tenant_id")?.Value);
        Assert.Equal("commander", principal.FindFirst("role")?.Value);
    }

    [Fact]
    public async Task Logout_OmitsIdTokenHint_RevokesRefreshToken_AndBackchannelLogoutRejectsJtiReplayAndOversizedBody()
    {
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        // 1. Interactive logout: NO id_token_hint in endSessionUrl; includes logout_hint
        var authCookie1 = await PerformLoginAsync(factory, client, subject: "sub-logout-1", sid: "sid-logout-1");
        using var logoutRes = await client.SendAsync(CreateUiPost("/bff/logout", cookies: [$"__Host-bff_session={authCookie1}"]));
        Assert.Equal(HttpStatusCode.OK, logoutRes.StatusCode);
        var logoutDto = await logoutRes.Content.ReadFromJsonAsync<LogoutResponse>();
        Assert.NotNull(logoutDto?.EndSessionUrl);
        Assert.Contains("/endsession", logoutDto.EndSessionUrl, StringComparison.Ordinal);
        Assert.Contains("logout_hint=", logoutDto.EndSessionUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("id_token_hint", logoutDto.EndSessionUrl, StringComparison.Ordinal);
        Assert.NotEmpty(factory.OidcHandler.RevokedTokens);

        // 2. Back-channel logout: rejects nonce, accepts valid token once, rejects JTI replay, rejects oversized body
        var authCookie2 = await PerformLoginAsync(factory, client, subject: "sub-bc-2", sid: "sid-bc-2");

        var validLogoutToken = factory.OidcHandler.CreateBackchannelLogoutToken("sub-bc-2", "sid-bc-2", includeForbiddenNonce: false);
        using var firstBc = await client.PostAsync("/bff/backchannel-logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["logout_token"] = validLogoutToken,
        }));
        Assert.Equal(HttpStatusCode.OK, firstBc.StatusCode);

        // Replaying the exact same logout_token (same jti) MUST fail!
        using var replayBc = await client.PostAsync("/bff/backchannel-logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["logout_token"] = validLogoutToken,
        }));
        Assert.Equal(HttpStatusCode.BadRequest, replayBc.StatusCode);

        // Oversized body (> 16 KB) rejected with 413 Payload Too Large
        var hugeBody = new string('a', 20_000);
        using var hugeBc = await client.PostAsync("/bff/backchannel-logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["logout_token"] = hugeBody,
        }));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, hugeBc.StatusCode);

        using var afterBc = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={authCookie2}"]));
        Assert.Equal("anonymous", (await afterBc.Content.ReadFromJsonAsync<SessionResponseDto>())?.Kind);
    }

    [Fact]
    public async Task GuestAndTransactionCaps_AndUntouchedGuestShortTtl_AreEnforced()
    {
        using var factory = new BffTestAppFactory(
            _downstream.BaseUrl,
            GuestSessionMode.Lazy,
            autoCreateOnApiWrite: true,
            maxLiveGuestSessions: 2,
            maxPendingAuthTransactions: 2);
        using var client = factory.CreateHttpsClient();

        // Untouched guest #1 expires after 30 minutes
        using var g1 = await client.SendAsync(CreateUiPost("/bff/guest"));
        Assert.Equal(HttpStatusCode.Created, g1.StatusCode);
        var g1Cookie = ExtractCookieValue(g1, "__Host-bff_session");

        // Guest #2 performs a write -> promotes to 24h sliding window
        using var g2Write = await client.SendAsync(CreateUiPost("/api/guest/notes", new { text = "keep me" }));
        Assert.Equal(HttpStatusCode.OK, g2Write.StatusCode);
        var g2Cookie = ExtractCookieValue(g2Write, "__Host-bff_session");

        // Cap reached (2 live guests) -> 3rd guest rejected with 429
        using var g3 = await client.SendAsync(CreateUiPost("/bff/guest"));
        Assert.Equal(HttpStatusCode.TooManyRequests, g3.StatusCode);

        // Advance clock by 35 minutes: untouched guest #1 expired, written guest #2 still alive!
        factory.Clock.Advance(TimeSpan.FromMinutes(35));

        using var g1After = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={g1Cookie}"]));
        Assert.Equal("anonymous", (await g1After.Content.ReadFromJsonAsync<SessionResponseDto>())?.Kind);

        using var g2After = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={g2Cookie}"]));
        Assert.Equal("guest", (await g2After.Content.ReadFromJsonAsync<SessionResponseDto>())?.Kind);

        // Pending auth transaction cap (2 max) -> 3rd login start rejected with 429
        using var l1 = await client.SendAsync(CreateLoginNavigation("/bff/login"));
        using var l2 = await client.SendAsync(CreateLoginNavigation("/bff/login"));
        using var l3 = await client.SendAsync(CreateLoginNavigation("/bff/login"));
        Assert.Equal(HttpStatusCode.Redirect, l1.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, l2.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, l3.StatusCode);
    }

    [Fact]
    public async Task SpaIndexHtml_IsServedWithFreshPerRequestCspNonce_ZeroUnsafeInline_AndNoStore()
    {
        var tempWebRoot = Path.Combine(Path.GetTempPath(), $"bff-csp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWebRoot);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempWebRoot, "index.html"),
                """
                <!doctype html>
                <html><head><title>Test</title></head><body><app-root></app-root><script src="main.js" type="module"></script></body></html>
                """);

            using var factory = new BffTestAppFactory(_downstream.BaseUrl, webRootOverride: tempWebRoot);
            using var client = factory.CreateHttpsClient();

            using var res1 = await client.GetAsync("/");
            using var res2 = await client.GetAsync("/missions");

            Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
            Assert.Equal(HttpStatusCode.OK, res2.StatusCode);

            var csp1 = res1.Headers.GetValues("Content-Security-Policy").Single();
            var csp2 = res2.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("script-src-attr 'none'", csp1, StringComparison.Ordinal);
            Assert.DoesNotContain("unsafe-eval", csp1, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(@"(default-src|script-src|script-src-elem|script-src-attr|style-src-elem)[^;]*unsafe-inline", csp1);
            Assert.Contains("no-store", res1.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.True(res1.Headers.Contains("Strict-Transport-Security"));

            var nonce1 = Regex.Match(csp1, @"'nonce-([^']+)'").Groups[1].Value;
            var nonce2 = Regex.Match(csp2, @"'nonce-([^']+)'").Groups[1].Value;
            Assert.False(string.IsNullOrEmpty(nonce1));
            Assert.NotEqual(nonce1, nonce2);

            var html1 = await res1.Content.ReadAsStringAsync();
            Assert.Contains($"<app-root ngCspNonce=\"{nonce1}\">", html1, StringComparison.Ordinal);
            Assert.Contains($"<script nonce=\"{nonce1}\" src=\"main.js\" type=\"module\">", html1, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempWebRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "SecurityInvariant")]
    public async Task SpaDevProxy_InjectsFreshPerRequestCspNonce_StripsCookies_AndPreservesStaticAssets()
    {
        var receivedCookie = false;
        var devBuilder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        devBuilder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0));
        await using var devApp = devBuilder.Build();

        devApp.MapGet("/main.js", (Microsoft.AspNetCore.Http.HttpContext ctx) =>
        {
            if (ctx.Request.Headers.ContainsKey("Cookie"))
            {
                receivedCookie = true;
            }

            return Microsoft.AspNetCore.Http.Results.Content("console.log('ok');", "application/javascript; charset=utf-8");
        });

        devApp.Map("{**catch-all}", (Microsoft.AspNetCore.Http.HttpContext ctx) =>
        {
            if (ctx.Request.Headers.ContainsKey("Cookie"))
            {
                receivedCookie = true;
            }

            ctx.Response.Headers.Append("Set-Cookie", "__Host-bff_session=planted_by_dev_server; Path=/; Secure; HttpOnly; SameSite=Strict");
            ctx.Response.Headers.ETag = "\"dev-etag\"";
            return Microsoft.AspNetCore.Http.Results.Content(
                "<!doctype html><html><head><style>body{}</style></head><body><app-root></app-root><script src=\"/main.js\" type=\"module\"></script></body></html>",
                "text/html; charset=utf-8");
        });

        await devApp.StartAsync();
        var devBaseUrl = devApp.Services
            .GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
            .Addresses.First();

        try
        {
            using var factory = new BffTestAppFactory(_downstream.BaseUrl, spaDevServerUrl: devBaseUrl);
            using var client = factory.CreateHttpsClient();

            using var req1 = new HttpRequestMessage(HttpMethod.Get, "/dashboard");
            req1.Headers.Add("Accept", "text/html");
            req1.Headers.Add("Cookie", "__Host-bff_session=secret_session_value");
            using var res1 = await client.SendAsync(req1);

            using var req2 = new HttpRequestMessage(HttpMethod.Get, "/roster");
            req2.Headers.Add("Accept", "text/html");
            using var res2 = await client.SendAsync(req2);

            Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
            Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
            Assert.False(receivedCookie);
            Assert.False(res1.Headers.Contains("Set-Cookie"));
            Assert.False(res1.Headers.Contains("ETag"));
            Assert.Contains("no-store", res1.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var csp1 = res1.Headers.GetValues("Content-Security-Policy").Single();
            var csp2 = res2.Headers.GetValues("Content-Security-Policy").Single();
            var nonce1 = Regex.Match(csp1, @"'nonce-([^']+)'").Groups[1].Value;
            var nonce2 = Regex.Match(csp2, @"'nonce-([^']+)'").Groups[1].Value;
            Assert.False(string.IsNullOrEmpty(nonce1));
            Assert.NotEqual(nonce1, nonce2);

            var html1 = await res1.Content.ReadAsStringAsync();
            Assert.Contains($"<app-root ngCspNonce=\"{nonce1}\">", html1, StringComparison.Ordinal);
            Assert.Contains($"<style nonce=\"{nonce1}\">", html1, StringComparison.Ordinal);
            Assert.Contains($"<script nonce=\"{nonce1}\" src=\"/main.js\" type=\"module\">", html1, StringComparison.Ordinal);

            using var jsRes = await client.GetAsync("/main.js");
            Assert.Equal(HttpStatusCode.OK, jsRes.StatusCode);
            Assert.Equal("console.log('ok');", await jsRes.Content.ReadAsStringAsync());
        }
        finally
        {
            await devApp.StopAsync();
        }
    }

    [Fact]
    [Trait("Category", "SecurityInvariant")]
    public async Task SessionItems_EnforceIsolatedServerAndClientNamespaces_BffConfiguredModes_AndAtomicConcurrency()
    {
        using var factory = new BffTestAppFactory(
            _downstream.BaseUrl,
            extraConfig: new Dictionary<string, string?>
            {
                ["Bff:SessionData:MaxKeysPerSession"] = "3",
                ["Bff:SessionData:AllowUnlistedClientKeys"] = "false",
                ["Bff:SessionData:ClientAllowedKeys:tx.primary"] = "WriteOnce",
                ["Bff:SessionData:ClientAllowedKeys:tx.active"] = "Mutable",
                ["Bff:SessionData:ClientAllowedKeys:tx.race"] = "WriteOnce",
                ["Bff:SessionData:ClientAllowedKeys:tx.third"] = "Mutable",
                ["Bff:SessionData:ClientAllowedKeys:tx.fourth"] = "Mutable",
            });
        using var client = factory.CreateHttpsClient();

        // 1. Anonymous calls fail with 401 and never allocate cookies; UI guard still blocks missing X-CSRF.
        using var noCsrfRes = await client.GetAsync("/bff/session/items");
        Assert.Equal(HttpStatusCode.Forbidden, noCsrfRes.StatusCode);

        using var anonItemsRes = await client.SendAsync(CreateUiGet("/bff/session/items"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonItemsRes.StatusCode);
        Assert.False(anonItemsRes.Headers.Contains("Set-Cookie"));

        var sessionA = await PerformLoginAsync(factory, client, subject: "user-a", sid: "sid-a");
        var sessionB = await PerformLoginAsync(factory, client, subject: "user-b", sid: "sid-b");
        string[] cookieA = [$"__Host-bff_session={sessionA}"];
        string[] cookieB = [$"__Host-bff_session={sessionB}"];

        // 2. Unlisted keys are rejected with 403; server-only namespace is completely invisible to HTTP endpoints.
        using var unlistedWrite = await client.SendAsync(CreateUiPut(
            "/bff/session/items/tenant.role",
            new SetSessionItemRequest("attacker"),
            cookies: cookieA));
        Assert.Equal(HttpStatusCode.Forbidden, unlistedWrite.StatusCode);

        var sessionAHash = BffCookieService.HashSessionId(sessionA);
        var store = factory.Services.GetRequiredService<ISessionStore>();
        var serverWrite = await store.TrySetItemAsync(
            sessionAHash,
            SessionItemNamespace.ServerOnly,
            "tx.primary",
            "server-trusted-value",
            SessionItemWriteMode.WriteOnce,
            32,
            TimeSpan.FromHours(24),
            factory.Clock.GetUtcNow(),
            CancellationToken.None);
        Assert.True(serverWrite.Succeeded);

        // Even with the same key name ("tx.primary"), client namespace cannot see or overwrite server-only items.
        using var clientMissingBeforeOwnWrite = await client.SendAsync(CreateUiGet("/bff/session/items/tx.primary", cookies: cookieA));
        Assert.Equal(HttpStatusCode.NotFound, clientMissingBeforeOwnWrite.StatusCode);

        // 3. BFF-configured WriteOnce mode: browser sends only { value }; BFF stamps WriteOnce and blocks overwrite/delete.
        using var createOnce = await client.SendAsync(CreateUiPut(
            "/bff/session/items/tx.primary",
            new SetSessionItemRequest("order-100"),
            cookies: cookieA));
        Assert.Equal(HttpStatusCode.Created, createOnce.StatusCode);
        var createdDto = await createOnce.Content.ReadFromJsonAsync<SessionItemDto>();
        Assert.NotNull(createdDto);
        Assert.Equal("order-100", createdDto.Value);
        Assert.Equal("writeOnce", createdDto.Mode);

        // Server-only key remains completely untouched.
        var sessionASnapshot = await store.GetAsync(sessionAHash, CancellationToken.None);
        Assert.Equal("server-trusted-value", sessionASnapshot?.SafeServerItems["tx.primary"].Value);

        for (var i = 0; i < 3; i++)
        {
            using var readOnce = await client.SendAsync(CreateUiGet("/bff/session/items/tx.primary", cookies: cookieA));
            Assert.Equal(HttpStatusCode.OK, readOnce.StatusCode);
            var readDto = await readOnce.Content.ReadFromJsonAsync<SessionItemDto>();
            Assert.Equal("order-100", readDto?.Value);
            Assert.Equal("writeOnce", readDto?.Mode);
        }

        using var overwriteOnce = await client.SendAsync(CreateUiPut(
            "/bff/session/items/tx.primary",
            new SetSessionItemRequest("order-200"),
            cookies: cookieA));
        Assert.Equal(HttpStatusCode.Conflict, overwriteOnce.StatusCode);

        using var deleteOnce = await client.SendAsync(CreateUiDelete("/bff/session/items/tx.primary", cookies: cookieA));
        Assert.Equal(HttpStatusCode.Conflict, deleteOnce.StatusCode);

        // 4. BFF-configured Mutable mode: set (201), update (200), delete (204).
        using var createMutable = await client.SendAsync(CreateUiPut(
            "/bff/session/items/tx.active",
            new SetSessionItemRequest("step-1"),
            cookies: cookieA));
        Assert.Equal(HttpStatusCode.Created, createMutable.StatusCode);

        using var updateMutable = await client.SendAsync(CreateUiPut(
            "/bff/session/items/tx.active",
            new SetSessionItemRequest("step-2"),
            cookies: cookieA));
        Assert.Equal(HttpStatusCode.OK, updateMutable.StatusCode);
        var updatedDto = await updateMutable.Content.ReadFromJsonAsync<SessionItemDto>();
        Assert.Equal("step-2", updatedDto?.Value);
        Assert.Equal("mutable", updatedDto?.Mode);

        using var deleteMutable = await client.SendAsync(CreateUiDelete("/bff/session/items/tx.active", cookies: cookieA));
        Assert.Equal(HttpStatusCode.NoContent, deleteMutable.StatusCode);

        using var missingAfterDelete = await client.SendAsync(CreateUiGet("/bff/session/items/tx.active", cookies: cookieA));
        Assert.Equal(HttpStatusCode.NotFound, missingAfterDelete.StatusCode);

        // 5. Atomic concurrency: 10 parallel WriteOnce writes for the same key -> exactly 1 Created, 9 Conflict.
        var raceTasks = Enumerable.Range(0, 10).Select(i => client.SendAsync(CreateUiPut(
            "/bff/session/items/tx.race",
            new SetSessionItemRequest($"winner-{i}"),
            cookies: cookieA))).ToArray();
        var raceResponses = await Task.WhenAll(raceTasks);
        try
        {
            Assert.Equal(1, raceResponses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.Equal(9, raceResponses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        }
        finally
        {
            foreach (var r in raceResponses)
            {
                r.Dispose();
            }
        }

        // 6. Per-session key cap (3 client keys max: tx.primary + tx.race + tx.third = 3; 4th rejected with 409).
        using var thirdKey = await client.SendAsync(CreateUiPut(
            "/bff/session/items/tx.third",
            new SetSessionItemRequest("ok"),
            cookies: cookieA));
        Assert.Equal(HttpStatusCode.Created, thirdKey.StatusCode);

        using var fourthKey = await client.SendAsync(CreateUiPut(
            "/bff/session/items/tx.fourth",
            new SetSessionItemRequest("over-cap"),
            cookies: cookieA));
        Assert.Equal(HttpStatusCode.Conflict, fourthKey.StatusCode);

        // 7. Session isolation: session B cannot see session A's items.
        using var listB = await client.SendAsync(CreateUiGet("/bff/session/items", cookies: cookieB));
        Assert.Equal(HttpStatusCode.OK, listB.StatusCode);
        var listBDto = await listB.Content.ReadFromJsonAsync<SessionItemsListResponse>();
        Assert.NotNull(listBDto);
        Assert.Empty(listBDto.Items);

        // 8. Opt-in AllowUnlistedClientKeys uses BFF-owned ClientDefaultWriteMode (WriteOnce).
        using var unlistedFactory = new BffTestAppFactory(
            _downstream.BaseUrl,
            extraConfig: new Dictionary<string, string?>
            {
                ["Bff:SessionData:AllowUnlistedClientKeys"] = "true",
                ["Bff:SessionData:ClientDefaultWriteMode"] = "WriteOnce",
            });
        using var unlistedClient = unlistedFactory.CreateHttpsClient();
        var lockedSession = await PerformLoginAsync(unlistedFactory, unlistedClient, subject: "user-locked", sid: "sid-locked");
        string[] lockedCookie = [$"__Host-bff_session={lockedSession}"];

        using var defaultPolicyWrite = await unlistedClient.SendAsync(CreateUiPut(
            "/bff/session/items/tx.any-name",
            new SetSessionItemRequest("v1"),
            cookies: lockedCookie));
        Assert.Equal(HttpStatusCode.Created, defaultPolicyWrite.StatusCode);
        var lockedDto = await defaultPolicyWrite.Content.ReadFromJsonAsync<SessionItemDto>();
        Assert.Equal("writeOnce", lockedDto?.Mode);

        using var secondWriteRejected = await unlistedClient.SendAsync(CreateUiPut(
            "/bff/session/items/tx.any-name",
            new SetSessionItemRequest("v2"),
            cookies: lockedCookie));
        Assert.Equal(HttpStatusCode.Conflict, secondWriteRejected.StatusCode);
    }

    [Fact]
    [Trait("Category", "SecurityInvariant")]
    public async Task AuditHardening_EnforcesCustomRouteCsrf_GuestAutoCreateRateLimit_PerIpTxCap_AtomicWrites_SidLogout_AndTokenRecovery()
    {
        // 1. Custom non-/api YARP route (/graphql) gets full CSRF + Fetch Metadata + path normalization + AuthenticatedOnly.
        using (var customRouteFactory = new BffTestAppFactory(
            _downstream.BaseUrl,
            extraConfig: new Dictionary<string, string?>
            {
                ["Bff:ApiRoutes:0:RouteId"] = "graphql",
                ["Bff:ApiRoutes:0:Path"] = "/graphql/{**catch-all}",
                ["Bff:ApiRoutes:0:Policy"] = "AuthenticatedOnly",
            }))
        {
            using var customClient = customRouteFactory.CreateHttpsClient();

            using var noCsrfGraphql = await customClient.PostAsync("/graphql/query", JsonContent.Create(new { query = "{ me }" }));
            Assert.Equal(HttpStatusCode.Forbidden, noCsrfGraphql.StatusCode);

            using var anonGraphql = await customClient.SendAsync(CreateUiPost("/graphql/query", new { query = "{ me }" }));
            Assert.Equal(HttpStatusCode.Unauthorized, anonGraphql.StatusCode);

            var badPathCtx = await customRouteFactory.Server.SendAsync(ctx =>
            {
                ctx.Request.Method = HttpMethods.Post;
                ctx.Request.Scheme = "https";
                ctx.Request.Host = new HostString("app.test");
                ctx.Request.Path = "/graphql/admin";
                ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget = "/graphql/..%2fadmin";
            });
            Assert.Equal(StatusCodes.Status400BadRequest, badPathCtx.Response.StatusCode);
        }

        // 2. GuestAutoCreate on POST /api/guest/notes enforces GuestCreationRateLimiter, and per-IP login cap returns 429.
        using (var rateFactory = new BffTestAppFactory(
            _downstream.BaseUrl,
            extraConfig: new Dictionary<string, string?>
            {
                ["Bff:RateLimits:GuestPermitLimitPerMinute"] = "2",
                ["Bff:MaxPendingAuthTransactionsPerIp"] = "2",
            }))
        {
            using var rateClient = rateFactory.CreateHttpsClient();

            using var g1 = await rateClient.SendAsync(CreateUiPost("/api/guest/notes", new { text = "1" }));
            using var g2 = await rateClient.SendAsync(CreateUiPost("/api/guest/notes", new { text = "2" }));
            using var g3 = await rateClient.SendAsync(CreateUiPost("/api/guest/notes", new { text = "3" }));
            Assert.Equal(HttpStatusCode.OK, g1.StatusCode);
            Assert.Equal(HttpStatusCode.OK, g2.StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, g3.StatusCode);

            using var l1 = await rateClient.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/dashboard"));
            using var l2 = await rateClient.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/dashboard"));
            using var l3 = await rateClient.SendAsync(CreateLoginNavigation("/bff/login?returnUrl=/dashboard"));
            Assert.Equal(HttpStatusCode.Found, l1.StatusCode);
            Assert.Equal(HttpStatusCode.Found, l2.StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, l3.StatusCode);
        }

        // 3. Atomic writes prevent lost updates between sliding extend, token update, and WriteOnce item write;
        //    sid-only back-channel logout revokes session; invalid typ: JWT is rejected; corrupted tokens expire cleanly (401).
        using var factory = new BffTestAppFactory(_downstream.BaseUrl);
        using var client = factory.CreateHttpsClient();

        var sessionCookie = await PerformLoginAsync(factory, client, subject: "user-atomic", sid: "sid-only-test");
        var sessionHash = BffCookieService.HashSessionId(sessionCookie);
        var store = factory.Services.GetRequiredService<ISessionStore>();
        var now = factory.Clock.GetUtcNow();

        await Task.WhenAll(
            store.TrySetItemAsync(sessionHash, SessionItemNamespace.ServerOnly, "pin", "locked", SessionItemWriteMode.WriteOnce, 32, TimeSpan.FromHours(24), now, CancellationToken.None),
            store.TryExtendSlidingAsync(sessionHash, now.AddMinutes(10), now.AddMinutes(40), CancellationToken.None),
            store.TryUpdateTokensAsync(sessionHash, "corrupted-unreadable-ciphertext", now.AddMinutes(10), CancellationToken.None));

        var afterAtomic = await store.GetAsync(sessionHash, CancellationToken.None);
        Assert.NotNull(afterAtomic);
        Assert.Equal("locked", afterAtomic.SafeServerItems["pin"].Value);
        Assert.Equal("corrupted-unreadable-ciphertext", afterAtomic.EncryptedTokens);

        // Corrupted EncryptedTokens yields 401 session_expired (not 500) and clears the session.
        using var corruptedApiRes = await client.SendAsync(CreateUiGet("/api/admin/secrets", cookies: [$"__Host-bff_session={sessionCookie}"]));
        Assert.Equal(HttpStatusCode.Unauthorized, corruptedApiRes.StatusCode);
        Assert.Null(await store.GetAsync(sessionHash, CancellationToken.None));

        // Back-channel logout: reject typ=JWT; accept sid-only token (no sub) with typ=logout+jwt.
        var sidSession = await PerformLoginAsync(factory, client, subject: "user-sid-logout", sid: "sid-unique-99");
        var badTypToken = factory.OidcHandler.CreateBackchannelLogoutToken(subject: "user-sid-logout", sid: "sid-unique-99", typ: "JWT");
        using var badTypRes = await client.PostAsync(
            "/bff/backchannel-logout",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = badTypToken }));
        Assert.Equal(HttpStatusCode.BadRequest, badTypRes.StatusCode);

        var sidOnlyToken = factory.OidcHandler.CreateBackchannelLogoutToken(subject: null, sid: "sid-unique-99", typ: "logout+jwt");
        using var sidOnlyRes = await client.PostAsync(
            "/bff/backchannel-logout",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = sidOnlyToken }));
        Assert.Equal(HttpStatusCode.OK, sidOnlyRes.StatusCode);

        using var afterSidLogout = await client.SendAsync(CreateUiGet("/bff/session", cookies: [$"__Host-bff_session={sidSession}"]));
        var afterSidBody = await afterSidLogout.Content.ReadFromJsonAsync<SessionResponseDto>();
        Assert.Equal("anonymous", afterSidBody?.Kind);
    }

    private static HttpRequestMessage CreateUiPut(string path, object body, IEnumerable<string>? cookies = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, path);
        req.Headers.Add("X-CSRF", "1");
        req.Headers.Add("Origin", "https://app.test");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Sec-Fetch-Mode", "cors");
        req.Headers.Add("Sec-Fetch-Dest", "empty");
        req.Content = JsonContent.Create(body);
        if (cookies is not null)
        {
            req.Headers.Add("Cookie", string.Join("; ", cookies));
        }

        return req;
    }

    private static HttpRequestMessage CreateUiDelete(string path, IEnumerable<string>? cookies = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Delete, path);
        req.Headers.Add("X-CSRF", "1");
        req.Headers.Add("Origin", "https://app.test");
        req.Headers.Add("Sec-Fetch-Site", "same-origin");
        req.Headers.Add("Sec-Fetch-Mode", "cors");
        req.Headers.Add("Sec-Fetch-Dest", "empty");
        if (cookies is not null)
        {
            req.Headers.Add("Cookie", string.Join("; ", cookies));
        }

        return req;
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
        var tx = ExtractTxCookie(loginRes);
        var code = factory.OidcHandler.IssueCodeForAuthorizeRedirect(authorizeUri, subject: subject, sid: sid);

        using var completeRes = await client.SendAsync(CreateUiPost(
            "/bff/callback/complete",
            new CallbackCompleteRequest(code, state, null, null, InProcessOidcHandler.Issuer),
            cookies: [$"{tx.Name}={tx.Value}"]));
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

    private static (string Name, string Value) ExtractTxCookie(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var setCookies));
        var match = setCookies.First(c => c.StartsWith("__Host-bff_tx_", StringComparison.Ordinal));
        var pair = match.Split(';', 2)[0];
        var eq = pair.IndexOf('=');
        return (pair[..eq], pair[(eq + 1)..]);
    }

    private static string ExtractCookieValue(HttpResponseMessage response, string cookieName)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var setCookies));
        var prefix = $"{cookieName}=";
        var match = setCookies.First(c => c.StartsWith(prefix, StringComparison.Ordinal));
        return match[prefix.Length..].Split(';', 2)[0];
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
        Assert.Contains("max-age=31536000", response.Headers.GetValues("Strict-Transport-Security").Single(), StringComparison.Ordinal);
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-eval", csp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(default-src|script-src|script-src-elem|script-src-attr|style-src-elem)[^;]*unsafe-inline", csp);

        if (isCallback)
        {
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            Assert.DoesNotContain("unsafe-inline", csp, StringComparison.OrdinalIgnoreCase);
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
