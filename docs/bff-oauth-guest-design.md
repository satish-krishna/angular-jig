# BFF OAuth + Guest Sessions for `angular-jig` - Design Specification (v2, Hardened)

Status: Proposed (v2 hardened)
Date: 2026-12-17

## Overview

This specification defines a Backend-for-Frontend (BFF) hosted inside `angular-jig` under `bff/` (ASP.NET Core on `.NET 10` + YARP) that serves the Angular 22 SPA on a single HTTPS origin and manages two session types:

- **Authenticated users** signing in through interactive OAuth 2.0 / OIDC Authorization Code Flow with PKCE (`S256`).
- **Guest users** interacting with the app without signing in, supporting both **lazy** creation (explicit "Continue as Guest" or first guest write) and **eager** creation (automatic guest session on SPA bootstrap) under hard allocation bounds.

**Scope of the guarantee**: This design eliminates token theft and CSRF as attack classes. It does not remove XSS: script running in the SPA origin can still ride the active session while the tab is open. XSS is contained by SPA hardening (per-request CSP nonces eliminating `'unsafe-inline'`, plus Trusted Types and SRI tracked for follow-up), not by cookie or header checks alone.

All architectural decisions backing this specification are recorded in [`docs/adr/`](adr/README.md):

- [ADR-0001: Single-Origin `.NET 10` BFF with Backend-Only Token Isolation](adr/0001-bff-single-origin-token-isolation.md)
- [ADR-0002: 100% `SameSite=Strict` `__Host-Http-` Cookies with Per-Transaction Callback Trampoline](adr/0002-strict-cookies-and-callback-trampoline.md)
- [ADR-0003: UI-Only BFF Endpoint Enforcement (`Sec-Fetch-*`, `X-CSRF`, Path Normalization) and Guard Matrix](adr/0003-ui-only-bff-access-and-exceptions.md)
- [ADR-0004: Unified Guest and Authenticated Sessions with Bounded Allocation; Guests Call Downstream as the BFF](adr/0004-dual-lazy-eager-guest-sessions-and-upgrade.md)
- [ADR-0005: Integrating BFF Auth with `angular-jig`'s Constitution and Offline Browser Gates](adr/0005-angular-jig-constitution-and-harness-compatibility.md)

## Security invariants

1. **Zero tokens in the browser (including logout)**: `access_token`, `refresh_token`, `id_token`, and PKCE `code_verifier` never enter browser JS, Web Storage, or HTTP responses/URLs. `POST /bff/logout` never sends `id_token_hint` through the browser.
2. **Strict opaque cookies + duplicate rejection**: Every cookie emitted by `BffHost` uses `__Host-Http-` with `HttpOnly; Secure; SameSite=Strict; Path=/` and no `Domain` (`__Host-Http-bff_session` and per-transaction `__Host-Http-bff_tx_{txKey}`). Requests carrying duplicate `__Host-Http-bff_session` or `__Host-Http-bff_tx_*` cookie names are rejected (`400 Bad Request`).
3. **Hashed session keys & per-session token encryption**: `ISessionStore` keys records by `SHA-256(sessionId)` (never raw session IDs), and encrypts tokens with a per-session Data Protection purpose (`Bff.SessionTokens.v1:{sessionKeyHash}`).
4. **Interactive PKCE + authenticated token endpoint**: Human login always uses Authorization Code + PKCE (`S256`) with confidential client authentication, asymmetric `alg` allowlist (`RS256`, `ES256`, `PS256`), and RFC 9207 `iss` validation. Every login rotates `sessionId` and deletes the previous session (guest or authenticated).
5. **Pre-routing path normalization + UI-only guard matrix**: Encoded slashes (`%2F`), backslashes (`\`, `%5C`), dot segments (`..`), and double slashes (`//`) on `/bff/*` and `/api/*` are rejected before routing. All XHR routes enforce `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Mode: cors|same-origin`, `Sec-Fetch-Dest: empty`, `X-CSRF: 1` (including on `GET`), and `Origin` validation (required on unsafe methods, and validated whenever present on `GET`). CORS is disabled.
6. **Bidirectional YARP hygiene**: Inbound strips `Cookie`, `Authorization`, `X-Bff-*`, `X-Guest-*`, and client-supplied `Forwarded`/`X-Forwarded-*`. Outbound strips `Set-Cookie` from all downstream responses.
7. **Guests call as the BFF**: A guest's API call carries the BFF's own `client_credentials` access token from the IdP. Downstream APIs see one application and never learn which guest is calling; a guest's own data lives in its BFF session. Zero guest identity headers (ADR-0004).
8. **Nonced CSP + transport hardening**: `BffHost` stamps a fresh 128-bit CSP nonce onto `index.html` (`<app-root ngCspNonce="...">`, `script-src` and `style-src-elem` nonced, `script-src-attr 'none'`; the only inline allowance is `style-src-attr 'unsafe-inline'` for `@ng-icons/lucide` markup, ADR-0001 decision 6), emits `Strict-Transport-Security: max-age=31536000; includeSubDomains; preload`, emits `Cache-Control: no-store` on `/bff/*`, `/api/*`, the trampoline, and nonced `index.html`, and scrubs `/bff/callback` query strings from logs.

## Architecture

```mermaid
flowchart LR
    subgraph Browser["Browser (angular-jig SPA)"]
        App["Angular 22 SPA<br/>AuthSessionService + ViewModels<br/>No tokens in JS, storage, or URLs"]
        Cookie["Cookie Jar<br/>__Host-Http-bff_session (Strict, HttpOnly)<br/>__Host-Http-bff_tx_{txKey} (Strict, HttpOnly)"]
    end

    subgraph BFF["BffHost (ASP.NET Core .NET 10 + YARP, single origin)"]
        Guard["Path Norm, HSTS, Nonced CSP,<br/>Sec-Fetch, X-CSRF, Origin, /64 Rate Limits"]
        Auth["/bff/* Endpoints<br/>Session, Guest, Login, Trampoline, Logout"]
        Proxy["YARP Reverse Proxy, explicit ApiRoutes allowlist<br/>Strip Inbound Cookies/Forwarded & Outbound Set-Cookie"]
        Spa["Nonced SPA Static Files (prod) /<br/>ng serve Proxy (dev)"]
        Refresh["Single-Flight Token Refresh<br/>ISessionRefreshLock + Double-Check"]
        Store[("ISessionStore<br/>SHA-256 Keys, Per-Session Encrypted Tokens")]
        TxStore[("IAuthTransactionStore<br/>Capped, 10m TTL, PKCE Verifier, State, Nonce")]
    end

    IdP["OIDC Identity Provider<br/>Keycloak (dev) / In-Process OIDC (tests)"]
    Api["SampleDownstreamApi (.NET 10)<br/>Validates user tokens & the BFF's app token (one IdP)"]

    Browser <-->|"HTTPS same-origin<br/>Strict Cookie + Sec-Fetch + X-CSRF"| Guard
    Guard --> Auth
    Guard --> Proxy
    Guard --> Spa
    Auth <--> Store
    Auth <--> TxStore
    Auth <-->|"Back-channel /token, /revoke, JWKS (client auth)"| IdP
    Browser -.->|"302 Interactive Login / Logout (no tokens in URL)"| IdP
    Proxy <--> Store
    Proxy --> Refresh
    Refresh <-->|"Back-channel refresh_token"| IdP
    Proxy -->|"User token, or the BFF app token for guests (Cookies stripped)"| Api
    Api -->|"Response (Set-Cookie stripped)"| Proxy
```

## Interactive PKCE login, per-transaction trampoline, and guest upgrade

```mermaid
sequenceDiagram
    participant SPA as angular-jig (Browser)
    participant BFF as BffHost
    participant Store as Session & Tx Store
    participant IdP as OIDC IdP

    SPA->>BFF: Same-origin GET /bff/login?returnUrl=/recruit (carries Guest cookie if present)
    BFF->>BFF: Validate local returnUrl (reject //, /\, %5C, control chars) + enforce pending tx cap
    BFF->>Store: Save AuthTransaction (state -> txId, txKey, code_verifier, nonce, prevSessionId, prevGuestId, returnUrl, 10m TTL)
    BFF-->>SPA: 302 to IdP /authorize + Set-Cookie __Host-Http-bff_tx_{txKey}=txId (Strict, HttpOnly)

    SPA->>IdP: Interactive login (PKCE S256)
    IdP-->>SPA: 302 to /bff/callback?code=...&state=...&iss=...
    SPA->>BFF: Cross-site GET /bff/callback (Strict cookies withheld; query scrubbed from logs)
    BFF-->>SPA: 200 OK static trampoline + /bff/callback.js (no-store, no-referrer, strict CSP)

    SPA->>BFF: Same-origin POST /bff/callback/complete { code, state, iss } + X-CSRF: 1 (attaches Strict __Host-Http-bff_tx_{txKey})
    BFF->>Store: Atomic consume AuthTransaction by state + constant-time verify __Host-Http-bff_tx_{txKey}
    BFF->>IdP: Back-channel POST /token (code, code_verifier, client authentication)
    IdP-->>BFF: access_token, refresh_token, id_token
    BFF->>BFF: Validate id_token (JWKS, alg allowlist, iss, aud, exp, nonce) & RFC 9207 iss; discard id_token
    BFF->>BFF: Mint NEW 256-bit sessionId (session fixation defense)
    opt Previous guest session existed AND current __Host-Http-bff_session cookie still matches prevGuestSessionId
        BFF->>BFF: Invoke IGuestUpgradeHandler (validating guest data as untrusted input)
    end
    BFF->>Store: Delete previous session (guest or prior auth), save hashed new session + (sub, sid) index
    BFF-->>SPA: 200 OK { redirectTo: storedReturnUrl } + Set-Cookie __Host-Http-bff_session=newSessionId + clear __Host-Http-bff_tx_{txKey}
    SPA->>SPA: new URL(redirectTo, location.origin) origin check -> window.location.replace(redirectTo)
```

## Endpoint guard matrix

| Route | Request type | Required checks |
| --- | --- | --- |
| `GET /bff/session`, `POST /bff/guest`, `POST /bff/logout`, `POST /bff/callback/complete`, listed `ApiRoutes` (unlisted `/api/` paths: `404 route_not_listed`) | XHR / fetch | `Sec-Fetch-Site: same-origin`; `Sec-Fetch-Mode: cors\|same-origin`; `Sec-Fetch-Dest: empty`; `X-CSRF: 1` (including `GET`); exact `Origin` on unsafe methods and matching `Origin` whenever present on `GET`; FailClosed on missing Fetch Metadata; duplicate cookie rejection. |
| Static SPA routes | Navigation | No cookies read, no session writes; per-request CSP nonce (`ngCspNonce`) and `Cache-Control: no-store` on `index.html`. |
| `GET /bff/login` | Same-origin navigation | `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Mode: navigate`, `Sec-Fetch-Dest: document`; IPv4 / IPv6 `/64` rate limit; pending tx cap; strict `returnUrl` validation. |
| `GET /bff/callback` | Cross-site navigation | Static HTML trampoline (zero query params written to DOM), `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, strict CSP (`default-src 'none'; script-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`), query-string log scrubbing. |
| `GET /bff/callback.js` | Script | `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Dest: script`. |
| `POST /bff/backchannel-logout` | Server to server | Signed `logout_token` (JWKS, asymmetric `alg` allowlist, `iss`, `aud`, `iat`, `exp`, `events`, no `nonce`, `sub`/`sid`, `jti` replay cache, throttled unknown-`kid` JWKS refresh), rate limit, `16 KB` body size cap, optional IP allowlist. |
| `/hubs/*` WebSocket upgrade *(follow-up)* | WebSocket | Mandatory exact `Origin`, `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Mode: websocket`, valid session cookie, WebSockets-only transport (no `EventSource`), periodic live session re-checks. |
| File downloads / images under `/api/*` *(follow-up)* | XHR / fetch | Fetched as a `Blob` under XHR guard; if navigation is unavoidable, guarded `POST /bff/download-ticket` issues a 30-second single-use session-bound URL. |

## Session bounds, guest lifecycle, and downstream tokens

- **Authenticated sessions**: Default 30-minute sliding idle TTL and 12-hour absolute TTL (neither exceeding the IdP refresh token lifetime).
- **Guest sessions**: Untouched guest sessions start with a 30-minute idle TTL and extend to 24-hour sliding (7-day absolute) on first write (`HasWritten = true`). Global caps limit live guest sessions (`MaxLiveGuestSessions`) and pending `AuthTransaction` records (`MaxPendingAuthTransactions`, 10-minute TTL). Rate limits partition by IPv4 address or IPv6 `/64` using `ForwardedHeaders` configured with known proxies only.
- **Downstream credentials**:
  - `Authenticated`: YARP forwards `Authorization: Bearer <user_access_token>` (never `id_token`). Downstream APIs validate the IdP JWT and filter assets strictly by verified `sub`, `tenant_id`, and `roles`.
  - `Guest`: YARP forwards the BFF's own `client_credentials` access token, cached and shared by every guest; nothing identifying the guest is sent. If the IdP will not issue it, the call gets `503 app_token_unavailable` and the guest session is kept.
- **Logout**: `POST /bff/logout` deletes the session, revokes `refresh_token` (RFC 7009), clears `__Host-Http-bff_session`, and returns an end-session URL carrying `client_id`, `post_logout_redirect_uri`, and optional `logout_hint` — never `id_token_hint`.

## Per-request CSP nonces prototype (SPA hardening)

When `BffHost` serves `index.html` (on `/`, `/index.html`, and SPA fallback routes):

1. `SecurityHeadersMiddleware` generates a fresh 128-bit cryptographic nonce per request (`HttpContext.Items["Bff.CspNonce"]`) and emits `Content-Security-Policy: default-src 'self'; script-src 'self' 'nonce-{nonce}'; script-src-attr 'none'; style-src-elem 'self' 'nonce-{nonce}'; style-src-attr 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'` — **zero `'unsafe-eval'`, zero inline scripts/event handlers, and zero un-nonced `<style>` tags**.
2. `BffHost` serves `index.html` with `Cache-Control: no-store`, rewriting `<app-root>` to `<app-root ngCspNonce="{nonce}">` and stamping `nonce="{nonce}"` on `<script>` and `<style>` tags in `index.html`.
3. Angular 22 reads `ngCspNonce` from `<app-root>` automatically and attaches `nonce="{nonce}"` to every runtime `<style>` tag it creates for component styles.
4. Empirical Chromium testing (`bff/scripts/check-csp-nonces.mjs`) uncovered and resolved three real framework interactions: Angular's production `inlineCritical` emitted `onload="this.media='all'"` (fixed by setting `optimization.styles.inlineCritical: false` in `angular.json`), Zod v4 probed `new Function('')` for JIT compilation (fixed by setting `z.config({ jitless: true })` in the lazy schema files), and `@ng-icons/lucide` icon markup carries a `style` attribute, written through `innerHTML` (the reason for `style-src-attr 'unsafe-inline'`; `style-src-elem` stays strictly nonced). An earlier version of this note blamed SpartanNG and the CDK; a 2026-12-23 measurement showed they write styles through CSSOM, which CSP does not govern, and that all 268 violations under `style-src-attr 'none'` came from the Lucide string.

## Drop-in library packaging

To make this hardened BFF model reusable across other `.NET 10` and Angular applications without copy-pasting security plumbing, the implementation is split into two self-contained libraries:

1. **`StrictBff.AspNetCore` (`bff/src/StrictBff.AspNetCore/`)**: Packable `.NET 10` NuGet class library (`dotnet pack`) exposing `AddStrictBff(...)`, `UseStrictBff()`, and `MapStrictBff()`, plus `IStrictBffBuilder` extension hooks (`AddSessionStore<T>()`, `AddAuthTransactionStore<T>()`, `AddRefreshLock<T>()`, `AddJtiReplayCache<T>()`, `AddGuestUpgradeHandler<T>()`) and configuration-driven `ApiRoutes`, `SignInErrorPath`, `PostLogoutRedirectPath`, and `SpaRootElementTag`. `bff/src/BffHost/Program.cs` stays a minimal drop-in host referencing `StrictBff.AspNetCore`.
2. **`@angular-jig/bff-auth` (`libs/bff-auth/`)**: Standalone Angular library (mapped via `tsconfig.json` and registered as the `bff-auth` library project in `angular.json`) exporting `provideBffAuth(...)`, `bffHttpInterceptor`, `AuthSessionService`, `requireAuthenticatedGuard`, `requireGuestOrAuthGuard`, and typed session DTOs. Consuming Angular apps keep using standard `HttpClient` with relative `/api/...` URLs and zero manual token handling.

## Verification strategy

1. **Static BFF security guardrails (`node bff/scripts/check-bff-security.mjs`)**: Mechanically rejects `SameSiteMode.Lax`/`None`, `HttpOnly = false`, `Secure = false`, CORS registration, disabled JWT validation, any `'unsafe-inline'` in `script-src`/`style-src-elem` or `'unsafe-eval'` anywhere, `id_token_hint`, `X-Bff-Guest-Id`, direct cookie calls outside `BffCookieService`, any `StrictBff.AspNetCore` or `BffHost` endpoint missing `.RequireUiXhr()` or `.AllowProtocolException(...)`, and any `localStorage`/`sessionStorage`/`document.cookie`/`Authorization` header inside `libs/bff-auth/src/` (plus `document.cookie`/`Authorization` across `src/app/`).
2. **Automated BFF security invariant tests & library packaging (`dotnet test bff/BffHost.sln --filter "Category=SecurityInvariant"`, `dotnet pack`)**: Verifies hashed session keys, per-session Data Protection purposes, per-transaction `__Host-Http-bff_tx_{txKey}` multi-tab login, duplicate cookie rejection, pre-routing path-trick rejection (`%2F`, `%5C`, `..`, `//`), outbound `Set-Cookie` stripping, inbound `Forwarded` stripping, zero `id_token_hint` on logout, guest cookie re-check on upgrade, re-login session rotation without cross-user merge, `alg` allowlist, back-channel logout `jti` replay rejection, `GET` `Origin` validation, strict `returnUrl` validation, HSTS, untouched-guest TTL, global guest/tx caps, per-request CSP nonce stamping, and NuGet packaging of `StrictBff.AspNetCore`.
3. **Angular constitution + real browser CSP nonce verification**: Standalone library typecheck (`npx tsc -p libs/bff-auth/tsconfig.lib.json --noEmit`), all 28 house rules (`npm run lint`, `npm run count`, `npm run check:wiring`, `npm run check:contrast`, `npm test` covering both `angular-jig` and `bff-auth`, `npm run build`, `check:boot`, `check:interaction`, `check:responsive`), plus Playwright verification (`bff/scripts/check-csp-nonces.mjs`) confirming zero `securitypolicyviolation` events under strict nonced CSP.
4. **Path-filtered real Keycloak E2E workflow (`.github/workflows/bff-auth-e2e.yml`, `bff/scripts/e2e-keycloak-auth.mjs`)**: Triggered on CI only when `bff/src/**`, `bff/keycloak/**`, `bff/docker-compose.yml`, `bff/scripts/e2e-keycloak-auth.mjs`, `libs/bff-auth/**`, or the workflow file change (plus manual `workflow_dispatch`). Boots real Keycloak (`http://localhost:8080`), `SampleDownstreamApi` (`http://127.0.0.1:5002`), and `BffHost` (`https://127.0.0.1:5001`) so Chromium exercises a genuinely cross-site OAuth redirect with `SameSite=Strict` cookies through lazy guest creation, PKCE login & session rotation, downstream private user-claim forwarding, deep-link reload, zero browser tokens, and logout without `id_token_hint`.

## Follow-up roadmap (Section B — tracked in GitHub issue)

The following production-scale capabilities are documented here and tracked as a dedicated follow-up issue ([Issue #9](https://github.com/satish-krishna/angular-jig/issues/9)) rather than bundled into PR #8:

1. **Trusted Types (`require-trusted-types-for 'script'`) & SRI audit**: Validate `@ng-icons/core`, `@spartan-ng/brain`, and Angular CDK under Trusted Types enforcement, adding an audited DOMPurify/Angular Trusted Types policy if SVG icon injection requires it.
2. **Per-audience downstream tokens (RFC 8693 Token Exchange / OBO)**: Add per-cluster target `Audience` metadata to allowlisted YARP clusters and cache `(sessionKeyHash, audience) → accessToken` so a compromised downstream API cannot replay a token against sibling APIs.
3. **SignalR WebSockets (`/hubs/*`) & single-use download tickets (`POST /bff/download-ticket`)**: Implement WebSocket upgrade guard (`Origin`, `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Mode: websocket`, WebSockets-only transport, live session re-checks and disconnect on logout) and 30-second single-use session-bound download URLs.
4. **AKS multi-pod production infrastructure**: Distributed Redis `ISessionStore`, `IAuthTransactionStore`, `ISessionRefreshLock`, and `jti` replay cache; shared Data Protection key ring in Azure Blob Storage protected by Azure Key Vault; `private_key_jwt` OIDC client authentication; `ForwardedHeaders` configured with known AKS/Front Door proxy CIDRs; and Azure Front Door / CDN `no-store` bypass rules.
