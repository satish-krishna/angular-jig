# BFF OAuth + Guest Sessions for `angular-jig` - Design Specification

Status: Proposed
Date: 2026-12-17

## Overview

This specification defines a Backend-for-Frontend (BFF) hosted inside `angular-jig` under `bff/` (ASP.NET Core on `.NET 10` + YARP) that serves the Angular 22 SPA on a single HTTPS origin and manages two session types:

- **Authenticated users** signing in through interactive OAuth 2.0 / OIDC Authorization Code Flow with PKCE (`S256`).
- **Guest users** interacting with the app without signing in, supporting both **lazy** creation (explicit "Continue as Guest" or first guest write) and **eager** creation (automatic guest session on SPA bootstrap).

All architectural decisions backing this specification are recorded in [`docs/adr/`](adr/README.md):

- [ADR-0001: Single-Origin .NET 10 BFF with Backend-Only Token Isolation](adr/0001-bff-single-origin-token-isolation.md)
- [ADR-0002: 100% `SameSite=Strict` `__Host-` Cookies with Same-Origin Callback Trampoline](adr/0002-strict-cookies-and-callback-trampoline.md)
- [ADR-0003: UI-Only BFF Endpoint Enforcement (`Sec-Fetch-*` + `X-CSRF`) and Exceptions](adr/0003-ui-only-bff-access-and-exceptions.md)
- [ADR-0004: Unified Guest and Authenticated Sessions Supporting Lazy and Eager Creation](adr/0004-dual-lazy-eager-guest-sessions-and-upgrade.md)
- [ADR-0005: Integrating BFF Auth with `angular-jig`'s Constitution and Offline Browser Gates](adr/0005-angular-jig-constitution-and-harness-compatibility.md)

## Security invariants

1. **Zero tokens in the browser**: `access_token`, `refresh_token`, `id_token`, and PKCE `code_verifier` live exclusively in the BFF's server-side store (encrypted at rest via ASP.NET Core Data Protection) and never appear in browser JavaScript, Web Storage, or HTTP responses to the SPA.
2. **Strict opaque cookies only**: Every cookie emitted by `BffHost` uses the `__Host-` prefix with `HttpOnly; Secure; SameSite=Strict; Path=/` and no `Domain`. Zero `SameSite=Lax` or `SameSite=None` cookies exist on the origin.
3. **Interactive PKCE whenever a user signs in**: Human login always uses interactive Authorization Code + PKCE (`S256`), even when `BffHost` is configured as a confidential client with a `client_secret`. Guest sessions never trigger interactive login or impersonate a user token.
4. **UI-only BFF access where the web platform allows**: All XHR endpoints (including `GET /bff/session` and `GET /api/**`) require `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Mode: cors|same-origin`, `Sec-Fetch-Dest: empty`, and `X-CSRF: 1`, with CORS disabled and `frame-ancestors 'none'`. Only five explicit protocol boundaries are exempted (documented below and in [ADR-0003](adr/0003-ui-only-bff-access-and-exceptions.md)).
5. **No session allocation on `GET`**: Static files, SPA routes, and `GET /bff/session` never write to the session store, preventing crawlers and health checks from exhausting backend state.

## Architecture

```mermaid
flowchart LR
    subgraph Browser["Browser (angular-jig SPA)"]
        App["Angular 22 SPA<br/>AuthSessionService + ViewModels<br/>No tokens in JS or Web Storage"]
        Cookie["Cookie Jar<br/>__Host-bff_session (Strict, HttpOnly)<br/>__Host-bff_tx (Strict, HttpOnly, 10m)"]
    end

    subgraph BFF["BffHost (ASP.NET Core .NET 10 + YARP, single origin)"]
        Guard["Security Headers, Fetch Metadata,<br/>CSRF (X-CSRF: 1) & Rate Limiting"]
        Auth["/bff/* Endpoints<br/>Session, Guest, Login, Trampoline, Logout"]
        Proxy["/api/* YARP Reverse Proxy<br/>Strip Cookie, Attach Bearer / Guest Auth"]
        Spa["SPA Static Files (prod) /<br/>ng serve Proxy (dev)"]
        Refresh["Single-Flight Token Refresh<br/>ISessionRefreshLock + CAS"]
        Store[("ISessionStore<br/>Encrypted Tokens + Guest Data")]
        TxStore[("IAuthTransactionStore<br/>PKCE Verifier, State, Nonce")]
    end

    IdP["OIDC Identity Provider<br/>Keycloak (dev) / In-Process OIDC (tests)"]
    Api["SampleDownstreamApi (.NET 10)<br/>Validates User JWT & BFF Guest JWT"]

    Browser <-->|"HTTPS same-origin<br/>Strict Cookie + Sec-Fetch + X-CSRF"| Guard
    Guard --> Auth
    Guard --> Proxy
    Guard --> Spa
    Auth <--> Store
    Auth <--> TxStore
    Auth <-->|"Back-channel /token, /revoke, JWKS"| IdP
    Browser -.->|"302 Interactive Login / Logout"| IdP
    Proxy <--> Store
    Proxy --> Refresh
    Refresh <-->|"Back-channel refresh_token"| IdP
    Proxy -->|"Bearer access_token (auth)<br/>or Guest JWT/App Token (guest)<br/>Cookie stripped"| Api
```

## Session state machine

Every browser is in one of three server-side states (plus `standalone` client-only mode exclusively for `angular-jig`'s local static Playwright harness on loopback — see [ADR-0005](adr/0005-angular-jig-constitution-and-harness-compatibility.md)):

```mermaid
stateDiagram-v2
    [*] --> Anonymous: No cookie / expired cookie
    Anonymous --> Guest: POST /bff/guest (eager bootstrap or explicit)<br/>or lazy auto-create on guest write
    Anonymous --> Authenticated: GET /bff/login -> IdP PKCE -> /bff/callback -> POST /bff/callback/complete
    Guest --> Authenticated: GET /bff/login -> IdP PKCE -> /bff/callback -> POST /bff/callback/complete<br/>(rotate session ID + upgrade hook + delete guest)
    Guest --> Anonymous: POST /bff/logout or TTL expiry
    Authenticated --> Anonymous: POST /bff/logout, back-channel logout,<br/>refresh failure, or TTL expiry
```

| State | Backend store entry | Cookie | Downstream `/api/*` auth | TTL policy |
| --- | --- | --- | --- | --- |
| `Anonymous` | None (zero writes) | None | Only `AllowAnonymous` routes | None |
| `Guest` | `BffSession` (`Kind = Guest`, `GuestId`, `PublicSessionId`, `GuestData`) | `__Host-bff_session` (`SameSite=Strict`) | Pluggable guest strategy (`SignedGuestJwt` default); never interactive login | Sliding (24h) + Absolute max (7d) |
| `Authenticated` | `BffSession` (`Kind = Authenticated`, `Sub`, `Sid`, claims, encrypted `TokenSet`) | `__Host-bff_session` (`SameSite=Strict`, rotated on login) | `Authorization: Bearer <access_token>` (auto-refreshed) | Sliding idle (60m) + Absolute max (12h) |

## Strict cookies and same-origin callback trampoline

All cookies emitted by `BffHost` carry `__Host-`, `HttpOnly`, `Secure`, `SameSite=Strict`, `Path=/`, and no `Domain` ([ADR-0002](adr/0002-strict-cookies-and-callback-trampoline.md)):

- **External deep links stay authenticated**: Clicking `https://app.example.com/missions/42` from Slack or email fetches static `index.html` without needing a cookie. Once Angular boots on the BFF origin, its `provideAppInitializer` fires a same-origin `GET /bff/session` request, and the browser automatically attaches `SameSite=Strict` `__Host-bff_session`.
- **Same-origin callback trampoline**: When the IdP redirects `302` back to `GET /bff/callback?code=...&state=...`, browsers strip `SameSite=Strict` cookies on that cross-site navigation. `GET /bff/callback` therefore performs no cookie reads and no token exchange — it returns a minimal static HTML page (`CSP: default-src 'none'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'`, `Referrer-Policy: no-referrer`, `Cache-Control: no-store`) loading `/bff/callback.js`. That script runs in the BFF's own origin and immediately posts `{ code, state, error }` to `POST /bff/callback/complete` with `X-CSRF: 1`, which carries the `SameSite=Strict` `__Host-bff_tx` cookie. Upon success, `/bff/callback.js` calls `window.location.replace(redirectTo)` to scrub `?code&state` from browser history.

## Interactive login (PKCE) and guest-to-user upgrade

```mermaid
sequenceDiagram
    participant SPA as angular-jig (Browser)
    participant BFF as BffHost
    participant Store as Session & Tx Store
    participant IdP as OIDC IdP

    SPA->>BFF: Same-origin GET /bff/login?returnUrl=/recruit<br/>(Sec-Fetch-Site: same-origin; carries Strict __Host-bff_session if Guest)
    BFF->>BFF: Validate returnUrl is local relative path
    BFF->>BFF: Generate code_verifier, code_challenge (S256), state, nonce, txId
    BFF->>Store: Save AuthTransaction(state -> txId, code_verifier, nonce, returnUrl, prevGuestSessionId) [TTL 10m]
    BFF-->>SPA: 302 to IdP /authorize + Set-Cookie __Host-bff_tx=txId (HttpOnly, Secure, SameSite=Strict, Path=/)

    SPA->>IdP: Interactive login (user authenticates)
    IdP-->>SPA: 302 to /bff/callback?code=...&state=...
    SPA->>BFF: Cross-site GET /bff/callback?code=...&state=... (browser strips Strict cookies)
    BFF-->>SPA: 200 OK minimal HTML trampoline loading /bff/callback.js<br/>(strict CSP, Referrer-Policy: no-referrer, Cache-Control: no-store)

    SPA->>BFF: Same-origin POST /bff/callback/complete { code, state } + X-CSRF: 1<br/>(Sec-Fetch-Site: same-origin, Dest: empty; browser attaches Strict __Host-bff_tx)
    BFF->>Store: Atomic fetch & delete AuthTransaction by state
    BFF->>BFF: Constant-time verify txId == __Host-bff_tx cookie
    BFF->>IdP: Back-channel POST /token (code, code_verifier, redirect_uri, client_id, [client_secret])
    IdP-->>BFF: access_token, refresh_token, id_token, expires_in
    BFF->>BFF: Validate id_token (JWKS signature, iss, aud, exp, nonce)
    BFF->>BFF: Generate NEW 256-bit sessionId (session fixation defense)
    BFF->>Store: Save encrypted Authenticated session + index (sub, sid) -> newSessionId
    opt Previous guest session existed (captured at /bff/login)
        BFF->>BFF: Invoke IGuestUpgradeHandler(guestSession, authSession)
        BFF->>Store: Delete old guest session
    end
    BFF-->>SPA: 200 OK { redirectTo: returnUrl } + Set-Cookie __Host-bff_session=newSessionId (Strict) + clear __Host-bff_tx
    SPA->>SPA: window.location.replace(redirectTo) (scrubs ?code&state from history)
```

Key invariants:

- **Single-use transactions**: `IAuthTransactionStore.ConsumeAsync` deletes the transaction atomically on first read so callback replays fail.
- **Open-redirect defense**: `returnUrl` must begin with `/` (and not `//` or `/\`) and parse as a relative URI; invalid values fall back to `/`.
- **Session rotation**: Upgrading from `Guest` to `Authenticated` always generates a new `sessionId` and deletes the old guest record immediately.
- **Resilient guest upgrade**: `IGuestUpgradeHandler` migrates guest-scoped data (such as settings/drafts) to the authenticated `sub`. If the handler throws, the error is logged and reported via `guestUpgradeStatus: "failed"` on `/bff/session` rather than blocking sign-in.

## Dual lazy and eager guest sessions

Both modes share one configuration model (`BffOptions.Guest`) and one minting endpoint (`POST /bff/guest`) ([ADR-0004](adr/0004-dual-lazy-eager-guest-sessions-and-upgrade.md)):

```csharp
public enum GuestSessionMode
{
    Lazy,
    Eager
}

public enum GuestDownstreamAuthMode
{
    SignedGuestJwt,
    ClientCredentialsWithGuestHeader,
    TrustedHeadersOnly
}

public sealed class GuestSessionOptions
{
    public bool Enabled { get; set; } = true;
    public GuestSessionMode Mode { get; set; } = GuestSessionMode.Lazy;
    public bool AutoCreateOnApiWrite { get; set; } = true;
    public TimeSpan SlidingExpiration { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan AbsoluteExpiration { get; set; } = TimeSpan.FromDays(7);
    public GuestDownstreamAuthMode DownstreamAuth { get; set; } = GuestDownstreamAuthMode.SignedGuestJwt;
}
```

- **SPA bootstrap**: Angular calls `GET /bff/session` (read-only, includes `X-CSRF: 1`). When anonymous, the BFF returns `{ "kind": "anonymous", "guestPolicy": { "enabled": true, "mode": "lazy|eager", "autoCreateOnApiWrite": true }, "loginUrl": "/bff/login" }`.
- **Eager mode**: Seeing `kind === "anonymous"` and `guestPolicy.mode === "eager"` (and not immediately after an explicit user logout), `AuthSessionService` calls `POST /bff/guest` with `X-CSRF: 1`. Only real browsers executing the SPA allocate guest sessions.
- **Lazy mode**: Angular stays `anonymous` until either the user chooses "Continue as Guest" (`POST /bff/guest`) or performs a mutating call to an `/api/*` route tagged `GuestAutoCreate` (when `AutoCreateOnApiWrite` is enabled), which lazily mints the guest session and sets `__Host-bff_session` on the proxied response.
- **No silent downgrade**: Calling `POST /bff/guest` while already `Authenticated` returns `409 Conflict`. Calling it while already `Guest` is idempotent (`200 OK`).
- **Post-logout behavior**: After explicit logout, Angular lands on a signed-out state instead of immediately re-creating a guest session in eager mode.

## Backend token refresh and concurrency

Because an Angular screen (such as `angular-jig`'s dashboard) fires parallel `/api/*` requests, concurrent token refreshes against a rotating refresh-token IdP would trigger reuse detection and revoke the session. `BffHost` serializes refreshes per session via `ISessionRefreshLock`:

```mermaid
sequenceDiagram
    participant R1 as API Request 1
    participant R2 as API Request 2
    participant Lock as ISessionRefreshLock (per sessionId)
    participant Store as ISessionStore
    participant IdP as IdP /token

    par Concurrent requests see access_token within RefreshSkew (60s)
        R1->>Lock: AcquireAsync(sessionId)
        R2->>Lock: AcquireAsync(sessionId)
    end
    R1->>Store: Re-read session (still expiring)
    R1->>IdP: POST /token (grant_type=refresh_token)
    IdP-->>R1: New access_token + rotated refresh_token
    R1->>Store: Save encrypted TokenSet
    R1->>Lock: Release
    R2->>Store: Re-read session (already refreshed)
    R2->>Lock: Release (0 extra IdP calls)
```

- **Terminal refresh failure**: On `invalid_grant` or `400`/`401` from the IdP, `BffHost` deletes the session, clears `__Host-bff_session`, and returns `401 Unauthorized` JSON (`{ "error": "session_expired", "loginUrl": "/bff/login" }`).
- **Sliding TTL write throttling**: `/api/*` traffic extends `SlidingExpiresAt` only when more than 20% of the sliding window has elapsed. `GET /bff/session?keepAlive=false` never extends sliding expiration.

## UI-only endpoint access policy and exceptions

`BffHost` enforces Fetch Metadata (`Sec-Fetch-*`), `X-CSRF: 1`, `Origin` validation, disabled CORS, and `frame-ancestors 'none'` across the request pipeline ([ADR-0003](adr/0003-ui-only-bff-access-and-exceptions.md)). Non-browser clients (`curl`, bots) cannot be cryptographically distinguished on the open internet, so authenticated endpoints rely on PKCE-minted `HttpOnly` cookies and unauthenticated/guest endpoints rely on strict per-IP rate limiting (plus optional edge bot challenges in production).

| Endpoint | Caller | `X-CSRF: 1` | `Sec-Fetch-*` Policy | Exception rationale |
| --- | --- | --- | --- | --- |
| `GET /`, `/*.js`, `/*.css`, SPA routes | Browser top-level navigation | No | Allow `navigate`, `cross-site`, `none` | **Exception 1**: Bookmarks and external deep links must load the static SPA shell; zero session writes or secrets. |
| `GET /bff/login` | UI `window.location.assign` | No | `same-origin` + `navigate` + `document` | **Exception 2**: Top-level browser navigations cannot attach custom headers; `same-origin` still blocks cross-site login bounces. |
| `GET /bff/callback` | IdP cross-site `302` redirect | No | Allow `cross-site` + `navigate` + `document` | **Exception 3**: Arrives from external IdP; reads no cookies and performs no token exchange, serving only the static HTML trampoline. |
| `GET /bff/callback.js` | `<script>` tag in trampoline HTML | No | `same-origin` + `script` | **Exception 4**: Static script loaded by `/bff/callback`; zero secrets. |
| `POST /bff/backchannel-logout` | IdP server-to-server | No | Exempt (non-browser) | **Exception 5**: Authenticated cryptographically via signed OIDC `logout_token` JWT (JWKS) plus optional IP allowlist. |
| `POST /bff/callback/complete` | `/bff/callback.js` `fetch()` | **Required** | `same-origin` + `cors\|same-origin` + `empty` | None — locked to UI XHR + `Strict` `__Host-bff_tx`. |
| `GET /bff/session` | Angular `HttpClient` | **Required** | `same-origin` + `cors\|same-origin` + `empty` | None — blocks address-bar reads and cross-site probing. |
| `POST /bff/guest` | Angular `HttpClient` | **Required** | `same-origin` + `cors\|same-origin` + `empty` | None — locked to UI XHR + per-IP rate limit. |
| `POST /bff/logout` | Angular `HttpClient` | **Required** | `same-origin` + `cors\|same-origin` + `empty` | None — locked to UI XHR. |
| `ANY /api/**` | Angular `HttpClient` | **Required** | `same-origin` + `cors\|same-origin` + `empty` | None — any future native `<img src>` or `<a download>` either fetches as a `Blob` via `HttpClient` or opts in explicitly per route. |

## Downstream API proxying and guest identity

YARP proxies `/api/{**catch-all}` to downstream services (`SampleDownstreamApi` in this repo):

1. **Strip untrusted headers**: Remove incoming `Cookie`, `Authorization`, `X-Bff-*`, and `X-Guest-*` so downstream APIs never see BFF cookies and clients cannot spoof identity.
2. **Enforce route access policy** (YARP route metadata): `AllowAnonymous`, `GuestOrAuthenticated`, `GuestAutoCreate`, or `AuthenticatedOnly`. Unauthorized calls always receive `401` JSON (`{ "error": "authentication_required", "sessionKind": "guest|anonymous", "loginUrl": "/bff/login" }`) — never `302` redirects.
3. **Attach upstream credentials**:
   - `Authenticated`: `Authorization: Bearer <access_token>` + `X-Bff-Session-Kind: authenticated`. Because `BffHost` forwards the user's own OAuth `access_token` (never the `id_token`, which is audienced solely to the BFF client), downstream APIs validate the JWT against the IdP's JWKS and read user-specific claims (`sub`, `tenant_id`, `roles`, `scope`) directly to authorize and filter user-owned resources (such as `/api/ops/assets`). Ensure the IdP maps required user claims and downstream API audience (`aud`) into the `access_token`. For multi-API topologies requiring narrower per-service audiences, `BffHost` can exchange the user's token via RFC 8693 Token Exchange (On-Behalf-Of) before proxying.
   - `Guest` (via `IGuestDownstreamAuthStrategy`):
     - `SignedGuestJwt` (default): short-lived (5-minute) asymmetric JWT signed by `BffHost` (`sub: guest_<ulid>`, `actor_type: guest`, `aud: downstream-api`) in `Authorization: Bearer` + `X-Bff-Session-Kind: guest`. Downstream APIs validate both IdP user tokens and BFF guest tokens under separate JWT schemes and filter assets uniformly by verified `sub` + `actor_type`.
     - `ClientCredentialsWithGuestHeader`: shared, cached app-level OAuth `client_credentials` token (narrow `guest` scope) + `X-Bff-Guest-Id: <guestId>`.
     - `TrustedHeadersOnly`: `X-Bff-Session-Kind: guest` + `X-Bff-Guest-Id: <guestId>` for private/mTLS-only networks.

## Logout and revocation

- **Interactive logout (`POST /bff/logout`, requires `X-CSRF: 1`)**: Deletes the session from `ISessionStore`, revokes `refresh_token` at the IdP's `revocation_endpoint` (RFC 7009, best effort), removes the `(sub, sid)` index, clears `__Host-bff_session`, and returns `{ "endSessionUrl": "<idp_end_session_url>" | null }`. Angular redirects via `window.location.assign(endSessionUrl)` when RP-Initiated Logout is enabled.
- **OIDC back-channel logout (`POST /bff/backchannel-logout`)**: Validates the signed `logout_token` JWT (JWKS signature, `iss`, `aud`, `iat`, `events["http://schemas.openid.net/event/backchannel-logout"]`, `sid`/`sub`, and absence of `nonce`), deletes every matching session via the `(sub, sid)` index, and returns `200 OK` with `Cache-Control: no-store`.

## Core C# contracts (`bff/src/BffHost`)

```csharp
public enum SessionKind
{
    Guest,
    Authenticated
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
    DateTimeOffset AbsoluteExpiresAt);

public sealed record AuthTransaction(
    string TxId,
    string CodeVerifier,
    string Nonce,
    string ReturnUrl,
    string? PreviousGuestSessionId,
    string? PreviousGuestId,
    DateTimeOffset CreatedAt);

public interface ISessionStore
{
    Task<BffSession?> GetAsync(string sessionId, CancellationToken ct);
    Task SetAsync(BffSession session, CancellationToken ct);
    Task DeleteAsync(string sessionId, CancellationToken ct);
    Task IndexIdpSessionAsync(string subject, string? sid, string sessionId, CancellationToken ct);
    Task<IReadOnlyList<string>> FindByIdpSessionAsync(string subject, string? sid, CancellationToken ct);
}

public interface IAuthTransactionStore
{
    Task SaveAsync(string state, AuthTransaction transaction, TimeSpan ttl, CancellationToken ct);
    Task<AuthTransaction?> ConsumeAsync(string state, CancellationToken ct);
}

public interface ISessionRefreshLock
{
    Task<IAsyncDisposable> AcquireAsync(string sessionId, CancellationToken ct);
}

public interface IGuestUpgradeHandler
{
    Task OnUpgradeAsync(BffSession guestSession, BffSession authenticatedSession, CancellationToken ct);
}

public interface IGuestDownstreamAuthStrategy
{
    Task ApplyAsync(BffSession guestSession, HttpRequestMessage upstreamRequest, CancellationToken ct);
}
```

## Integration with `angular-jig`

### Request pipeline and SPA serving

Middleware order in `BffHost`:

1. **Security headers**: `Content-Security-Policy` (including `frame-ancestors 'none'`), `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: strict-origin-when-cross-origin` (`no-referrer` on `/bff/callback`), `Cache-Control: no-store` on `/bff/*` and `/api/*`.
2. **Rate limiter**: Per-IP sliding-window limits on `POST /bff/guest` and `GET /bff/login`.
3. **UI-only origin, Fetch Metadata, and CSRF middleware**: Enforces the endpoint policy table above.
4. **`/bff/*` endpoints**: Session, guest, login, callback trampoline, callback complete, logout, back-channel logout.
5. **`/api/*` YARP proxy**: Never falls back to `index.html`; always returns JSON on `401`/`403`/`404`.
6. **SPA hosting**:
   - **Production**: Serves `dist/angular-jig/browser` (copied to `wwwroot/`), with immutable caching on hashed assets and `no-cache` on `index.html`. Non-`/bff`, non-`/api`, extensionless `GET` requests accepting `text/html` fall back to `index.html`.
   - **Development**: `BffHost` sits in front on `https://localhost:5001` and proxies SPA requests (including HMR WebSockets) to `ng serve` on `http://localhost:4200`, keeping `__Host-` `SameSite=Strict` cookies and OAuth redirect URIs identical to production.

### Angular architecture (constitution-compliant)

Details and harness compatibility rules live in [ADR-0005](adr/0005-angular-jig-constitution-and-harness-compatibility.md):

- **`src/app/auth/auth-session.service.ts`**: Singleton service owning private writable signals (`#state`, `#justLoggedOut`) and exposing readonly computed signals (`kind`, `isAuthenticated`, `isGuest`, `isAnonymous`, `isStandalone`, `user`, `guestPolicy`). Wired through `provideAppInitializer` in `src/app/app.config.ts`.
- **`src/app/auth/bff-http.interceptor.ts`**: Functional `HttpInterceptorFn` adding `X-CSRF: 1` to all same-origin `/bff/*` and `/api/*` requests (`GET` and mutations alike), never touching tokens, and syncing session state on `401`.
- **`src/app/auth/auth.guards.ts`**: Functional `CanActivateFn` guards (`requireAuthenticatedGuard`, `requireGuestOrAuthGuard`). In BFF-hosted mode, `dashboard`, `roster`, `detail/:id`, `missions`, and `threats` allow `GuestOrAuthenticated`; `recruit` and `settings` require `Authenticated` (demonstrating Guest → User PKCE upgrade and return to `/recruit`). In local loopback `standalone` mode (when `serveStatic` runs without `BffHost` during `npm run check:boot`, `check:interaction`, `check:responsive`, and `check:contrast`), guards allow rendering without errors so the untouched `harness/` stays green.
- **MVVM boundary**: `AppShellViewModel` and feature `*ViewModel`s inject `AuthSessionService`; feature components inject no services and never call `.subscribe()`; presentational components under `src/app/ui/` take signal `input()`s and `output()`s only. Every public ViewModel member is bound by its template so `npm run check:wiring` stays at zero.

## Repository layout inside `angular-jig`

```text
angular-jig/
├── docs/
│   ├── bff-oauth-guest-design.md
│   └── adr/
│       ├── README.md
│       ├── 0001-bff-single-origin-token-isolation.md
│       ├── 0002-strict-cookies-and-callback-trampoline.md
│       ├── 0003-ui-only-bff-access-and-exceptions.md
│       ├── 0004-dual-lazy-eager-guest-sessions-and-upgrade.md
│       └── 0005-angular-jig-constitution-and-harness-compatibility.md
├── .github/workflows/
│   └── bff-security-ci.yml          # Conventional Commits, BFF guardrails, .NET 10 SecurityInvariant tests, Angular gates
├── bff/
│   ├── global.json                  # .NET 10 SDK (10.0.100, rollForward: latestFeature)
│   ├── BffHost.sln
│   ├── docker-compose.yml           # Local Keycloak (preconfigured realm) + optional Redis
│   ├── keycloak/
│   │   └── bff-dev-realm.json
│   ├── scripts/
│   │   └── check-bff-security.mjs   # Static security guardrail gate (cookies, CORS, endpoint annotations, token isolation)
│   ├── src/
│   │   ├── BffHost/                 # ASP.NET Core (.NET 10) + YARP + /bff/* + SPA host
│   │   └── SampleDownstreamApi/     # Minimal API (.NET 10) validating User JWT + Guest JWT
│   └── tests/
│       └── BffHost.Tests/           # xunit (.NET 10) + WebApplicationFactory + in-process OIDC IdP
├── src/                             # Existing Angular 22 app (adds src/app/auth/*, src/app/sign-in/*, ViewModel wiring)
├── libs/                            # Existing vendored spartan/ui primitives
└── harness/                         # Untouched 28-rule enforcement constitution
```

## Verification strategy

1. **Static BFF security guardrails (`node bff/scripts/check-bff-security.mjs`)**: Mechanically rejects `SameSiteMode.Lax`/`None`, `HttpOnly = false`, `Secure = false`, CORS registration, disabled JWT validation, `unsafe-inline` in `script-src`, direct cookie calls outside `BffCookieService`, any `BffHost` endpoint missing `.RequireUiXhr()` or `.AllowProtocolException(...)`, and any `localStorage`/`sessionStorage`/`document.cookie`/`Authorization` header inside `src/app/auth/`.
2. **Automated BFF security invariant tests (`dotnet test bff/BffHost.sln --filter "Category=SecurityInvariant"`)**: Uses an in-process OIDC test IdP (real RSA keys, JWKS, `/authorize`, `/token` with real `S256` PKCE verification, signed user JWT `access_token` carrying `sub`/`tenant_id`/`role`/`scope`, `/revoke`, `/endsession`, back-channel logout trigger) and verifies every invariant: `__Host-` + `HttpOnly` + `Secure` + `SameSite=Strict` + `Path=/` on all cookies, callback trampoline + `POST /bff/callback/complete`, PKCE mismatch rejection, Login CSRF rejection, open-redirect rejection, `Sec-Fetch-*` and `X-CSRF: 1` enforcement (including on `GET /bff/session` and `GET /api/*`) plus the five documented exceptions, session rotation and `IGuestUpgradeHandler` on Guest → User upgrade, single-flight refresh under 10 concurrent requests, refresh failure clearing cookie with `401` JSON, lazy vs. eager guest policy, `AutoCreateOnApiWrite`, `409 Conflict` downgrade guard, cookie stripping + user claim forwarding to downstream APIs, and back-channel logout.
3. **Existing `angular-jig` constitution gates**: `npm run lint`, `npm test`, `npm run build`, `npm run check:boot`, `npm run check:interaction`, `npm run check:responsive`, `npm run check:contrast`, and `npm run check:wiring` must all pass with zero modifications to `harness/`.
4. **CI enforcement (`.github/workflows/bff-security-ci.yml`)**: Runs Conventional Commits validation, `check-bff-security.mjs`, Release `.NET 10` `SecurityInvariant` tests, and all Angular constitution and browser gates on every pull request.
