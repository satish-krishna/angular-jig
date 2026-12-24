# Concept: Single-Origin BFF for OAuth (PKCE) & Guest Sessions

## Overview

A single-origin **Backend-for-Frontend (BFF)** built on **ASP.NET Core (`.NET 10`) + YARP** serves the Angular SPA, terminates all OAuth 2.0 / OIDC flows on the server, and translates an opaque **`SameSite=Strict` `HttpOnly` `__Host-Http-` session cookie** into downstream API credentials. The browser **never** receives an OAuth token (`access_token`, `refresh_token`, `id_token`) or PKCE secret (`code_verifier`) — including on logout, where the BFF intentionally omits `id_token_hint`.

Authenticated users (interactive Authorization Code + PKCE `S256`), guest users (**lazy** or **eager** session creation), and **scoped session key/value storage** (for single-transaction or multi-transaction workflows) share one hardened server-side session model with atomic versioned mutations and strict isolation between server-trusted and browser-writable state.

**Built for drop-in reuse.** Rather than asking application teams to re-implement security-critical OAuth, cookie, CSP-nonce, CSRF, and reverse-proxy plumbing across apps, the complete architecture is packaged into two thin, opinionated libraries — **`StrictBff.AspNetCore`** (`.NET 10` NuGet package) and **`@angular-jig/bff-auth`** (Angular library). Consuming apps wire both sides in a few lines, continue using standard Angular `HttpClient`, and inherit every security invariant and CI guardrail out of the box.

**Scope of the guarantee.** This architecture eliminates browser token theft and cross-site request forgery (CSRF) as attack classes. It does not eliminate XSS: injected script running inside the SPA origin can still make same-origin calls for the life of the tab. XSS risk is contained by the SPA hardening pillar (per-request CSP nonces across dev and production, strict CSP directives, isolated server-only session state, and planned Trusted Types / SRI) rather than by cookies or CSRF headers alone.

---

## High-Level Architecture

```mermaid
flowchart LR
    subgraph Browser["Browser (Angular SPA + @angular-jig/bff-auth)"]
        SPA["Angular SPA - Standard HttpClient, zero tokens in JS or storage"]
        Jar["Cookie Jar - __Host-Http-bff_session (Strict, HttpOnly, Secure)"]
    end

    subgraph BFF["BFF Host (StrictBff.AspNetCore on .NET 10 + YARP)"]
        Guard["UI Guard - Path Norm, Route-Metadata CSRF, Nonced CSP, Sec-Fetch, X-CSRF, Origin, Rate Limits"]
        Auth["Auth & Session KV Endpoints - /bff/*"]
        Proxy["YARP Proxy - explicit ApiRoutes allowlist (path + methods + BffApiPolicy); unlisted -> 404"]
        Store[("Session Store - Hashed keys, Atomic Versioned State, Encrypted Tokens, ServerOnly & Client KV")]
    end

    IdP["OIDC Identity Provider (Interactive PKCE + client credentials for the BFF)"]
    API["Downstream APIs (Strict iss, aud, azp, sub & role checks)"]

    Browser <-->|"HTTPS same-origin + Strict Cookie + X-CSRF: 1"| Guard
    Guard --> Auth
    Guard --> Proxy
    Auth <--> Store
    Auth <-->|"Back-channel /token, /revoke, JWKS (client authenticated)"| IdP
    Browser -.->|"302 Interactive Login & Logout (zero tokens in URL)"| IdP
    Proxy <--> Store
    Proxy -->|"User token, or the BFF's client-credentials token for guests (request cookies stripped)"| API
    API -->|"Response (Set-Cookie stripped)"| Proxy
```

---

## Interactive PKCE Login, Strict-Cookie Trampoline & Guest Upgrade

Because every cookie carries `SameSite=Strict`, browsers withhold cookies on the cross-site `302` callback from the identity provider. Rather than weakening any cookie to `SameSite=Lax`, `GET /bff/callback` serves a minimal static HTML trampoline whose same-origin script completes the exchange via `POST /bff/callback/complete`, where the browser attaches the `Strict` per-transaction cookie.

```mermaid
sequenceDiagram
    participant SPA as Browser (Angular SPA)
    participant BFF as BFF Host
    participant Store as Session & Tx Store
    participant IdP as OIDC IdP

    SPA->>BFF: Same-origin GET /bff/login?returnUrl=/app (carries Guest cookie if present)
    BFF->>Store: Save AuthTransaction (state, txKey, code_verifier, nonce, prevGuestId, validated returnUrl, 5 min TTL, per-IP & global caps)
    BFF-->>SPA: 302 to IdP /authorize + Set-Cookie __Host-Http-bff_tx_{txKey} (Strict, HttpOnly)

    SPA->>IdP: Interactive login (PKCE S256)
    IdP-->>SPA: 302 to /bff/callback?code=...&state=...
    SPA->>BFF: Cross-site GET /bff/callback (Strict cookies withheld by browser)
    BFF-->>SPA: 200 static trampoline + /bff/callback.js (no-store, no-referrer, strict CSP)

    SPA->>BFF: Same-origin POST /bff/callback/complete (code & state in body, X-CSRF: 1)
    BFF->>Store: Atomic consume AuthTransaction by state, verify __Host-Http-bff_tx_{txKey} in constant time
    BFF->>IdP: Back-channel POST /token (code + code_verifier + client authentication)
    IdP-->>BFF: access_token, refresh_token, id_token
    BFF->>BFF: Validate id_token (iss, aud, exp, nonce, alg allowlist)
    BFF->>Store: Mint NEW sessionId, encrypt tokens, validated Guest merge, delete old Guest
    BFF-->>SPA: 200 stored returnUrl + Set-Cookie __Host-Http-bff_session (Strict) + clear tx cookie
    SPA->>SPA: window.location.replace(returnUrl) after same-origin check
```

Trampoline invariants:

- The HTML and script are completely static. Nothing from the query string — including `error` and `error_description` — is ever interpolated into the DOM.
- Headers: `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, and `Content-Security-Policy: default-src 'none'; script-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`.
- Each login transaction uses a unique cookie name `__Host-Http-bff_tx_{txKey}` (where `txKey` is non-secret) so concurrent tabs can sign in without clobbering one another.
- Any completion attempt for a given `state` — successful or failed — atomically consumes and deletes the transaction.
- `returnUrl` is read solely from the server-side transaction, never from the completion body, and the trampoline script verifies `new URL(returnUrl, location.origin).origin === location.origin` before navigating.

---

## Core Design Pillars

### 1. Zero Tokens in the Browser
OAuth tokens are encrypted at rest in the session store (`IDataProtector` with a per-session purpose string) and attached exclusively on the server side by YARP. Concurrent requests share a per-session **single-flight refresh lock** (fixed 512-stripe semaphore pool on single-node deployments; distributed lock with TTL on multi-pod AKS) so Refresh Token Rotation never triggers reuse detection. If token unprotection fails after a key rotation or pod restart (`CryptographicException`), the BFF deletes the unreadable session and returns a clean `401 session_expired` rather than an unhandled `500`.

### 2. 100% `SameSite=Strict` `__Host-Http-` Cookies
Every cookie issued by the BFF uses the `__Host-Http-` prefix with `HttpOnly; Secure; SameSite=Strict; Path=/`. External deep links continue to work cleanly because the SPA shell (`index.html`) is served without requiring a cookie, and Angular's post-boot `GET /bff/session` call is same-origin. Cookie parsing matches exact cookie names and rejects requests carrying duplicate cookies of the same name.

### 3. Lazy & Eager Guest Sessions with Bounded Allocation
`GET /`, static SPA assets, and `GET /bff/session` are strictly read-only and never allocate sessions. `GET /bff/session` advertises `guestPolicy` (`lazy` or `eager`):

- **`lazy`**: A guest session is minted only on explicit user action (`POST /bff/guest`) or on a write to a `GuestAutoCreate` API route.
- **`eager`**: Angular's startup initializer calls `POST /bff/guest` when no session exists. Because headless browsers execute startup scripts, allocation is bounded by rate limits and caps rather than relying on JavaScript execution as bot defense.

Both `POST /bff/guest` and `GuestAutoCreate` proxy routes enforce the same IPv4 / IPv6 `/64` rate limiter and an $O(1)$-tracked global live-guest cap. Untouched guest sessions expire rapidly (default: 30 minutes) and extend atomically only on first write (default: 24 hours). Authenticated sessions calling `POST /bff/guest` receive `409 Conflict`. Guests belong to the BFF (ADR-0004): a guest's API call carries the **BFF's own client-credentials token** from the IdP, the same for every guest, so downstream APIs see one application and never learn which guest is calling. A guest's own data lives in its BFF session, and the guest upgrade handler carries it into the user's session on sign-in.

### 4. Scoped Session Key/Value Storage (Isolated Namespaces & BFF-Owned Modes)
Sessions support storing and retrieving typed key/value metadata in two write modes so a session can be bound either to a **single named transaction** (`WriteOnce`: set once, read many, immutable thereafter — cannot be overwritten or deleted) or to **multi-transaction workflows** (`Mutable`: set, read, update, and remove many times).

```mermaid
flowchart LR
    subgraph ServerCode["BFF Server Code (ISessionDataService)"]
        SAPI["ServerOnly API - Get/Set/RemoveServerItemAsync"]
    end

    subgraph BrowserCode["Browser SPA (@angular-jig/bff-auth)"]
        CAPI["PUT/GET/DELETE /bff/session/items/{key} - Body contains value only"]
    end

    subgraph Policy["BFF Configuration (SessionDataOptions)"]
        Allowlist["ClientAllowedKeys: key -> WriteOnce or Mutable (AllowUnlistedClientKeys = false)"]
    end

    subgraph Session["BffSession (Atomic Versioned Record)"]
        ServerNS["ServerItems (ServerOnly - never exposed over HTTP)"]
        ClientNS["ClientItems (Client - governed by ClientAllowedKeys)"]
    end

    SAPI --> ServerNS
    CAPI --> Allowlist
    Allowlist -->|"Allowed key + server-owned mode"| ClientNS
    Allowlist -->|"Unlisted key"| Reject["403 session_item_key_not_allowed"]
```

Security invariants for session key/value storage:

- **Isolated namespaces**: `ServerOnly` keys (`BffSession.ServerItems`) are accessible only to backend C# code and are **never readable or writable over HTTP**. Browser scripts cannot overwrite or pre-claim server-trusted keys (such as tenant bindings, consent flags, or onboarding state).
- **BFF-config-owned write modes**: The browser never selects `WriteOnce` vs `Mutable` in the request payload (`PUT /bff/session/items/{key}` accepts only `{ "value": "..." }`). Each allowed browser key and its write mode are declared strictly in server-side `Bff:SessionData:ClientAllowedKeys`, with `AllowUnlistedClientKeys = false` (deny-by-default; unlisted keys return `403 session_item_key_not_allowed`).
- **Atomic versioned mutations**: Every write to a session — item writes, sliding-expiry extensions, guest-written promotions, and OAuth token refreshes — executes atomically with a monotonic `BffSession.Version` under unified serialization so concurrent requests can never erase a `WriteOnce` key or roll back a rotated refresh token.
- **Strict bounds**: Key length, character set, per-value UTF-8 byte size, and maximum item count per session are strictly capped.

### 5. Fail-Closed Typed Route Policies & UI-Only Endpoint Enforcement
Downstream routes are configured using the strongly typed `BffApiPolicy` enum (`AllowAnonymous`, `GuestOrAuthenticated`, `GuestAutoCreate`, `AuthenticatedOnly`) rather than raw strings. Startup validation rejects empty route definitions or undefined enum values, and the proxy transform evaluates policies through an exhaustive fail-closed `switch` (`default` → `AuthenticatedOnly`).

`UiAccessEnforcementMiddleware` enforces UI-only XHR guards on `/bff/*`, `/api/*`, **and** any custom YARP route whose endpoint metadata targets the downstream cluster (for example, `/graphql`), ensuring custom API prefixes cannot accidentally bypass CSRF checks. CORS is disabled, and requests missing Fetch Metadata headers fail closed.

### 6. SPA Hardening Against XSS (Per-Request CSP Nonces in Production & Dev)
The BFF generates a fresh 128-bit cryptographic nonce per HTML response, stamps `<app-root ngCspNonce="...">` and `<script>` / `<style>` tags in `index.html`, and emits a strict Content Security Policy:

```text
Content-Security-Policy: default-src 'self'; script-src 'self' 'nonce-<random>'; script-src-attr 'none'; style-src-elem 'self' 'nonce-<random>'; style-src-attr 'unsafe-inline'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'
```

- Zero `'unsafe-eval'`, zero inline scripts or event handlers, and zero un-nonced `<style>` blocks (`style-src-attr 'unsafe-inline'` is there only because `@ng-icons/lucide` icon markup carries a `style` attribute; see ADR-0001 decision 6).
- **Dev-server parity**: When `Bff:SpaDevServerUrl` is configured in local development, YARP proxies the Angular dev server and injects the exact same per-request CSP nonces and headers into HTML responses — with a bounded HTML buffer (`MaxDevProxyHtmlBytes`, default 2 MB, returning `502` on overflow) — so teams catch CSP violations during development rather than after deployment.
- Trusted Types (`require-trusted-types-for 'script'`) and third-party SRI verification are tracked as production hardening follow-ups.

### 7. Bidirectional Proxy Hygiene & Strict Downstream JWT Validation
- **Inbound**: YARP strips `Cookie`, `Authorization`, `X-Bff-*`, `X-Guest-*`, and untrusted client-supplied `Forwarded` / `X-Forwarded-*` headers before attaching server-minted credentials.
- **Outbound**: YARP strips `Set-Cookie` from every downstream response so a compromised API can never plant or overwrite BFF cookies.
- **Unified path normalization**: The guard middleware and YARP evaluate the exact same normalized path across `/bff`, `/api`, and all configured `ApiRoutes` prefixes, rejecting encoded slashes, backslashes, dot segments, and double slashes before routing.
- **Least-privilege downstream tokens**: Each YARP cluster receives a token scoped to that API's audience (via RFC 8693 token exchange or resource-scoped scopes) and attached only to allowlisted clusters. Downstream APIs strictly enforce `ValidateAudience = true`, `iss`, `azp` (matching the BFF client ID), presence of `sub`, plus endpoint-specific role/claim policies. Endpoints for signed-in users refuse the BFF's app token (recognized by `sub == azp`, per RFC 9068), and responses to it carry only data every guest may see.

---

## Drop-In Library Packaging

Security architectures decay when every team re-implements middleware ordering, cookie attributes, CSRF rules, PKCE state machines, YARP header stripping, and CSP nonce injection by hand. Packaging the pattern into two reusable libraries keeps every security invariant in one audited codebase and makes adoption a 5-minute integration:

```mermaid
flowchart TB
    subgraph Packages["Reusable Drop-In Libraries"]
        NetLib["StrictBff.AspNetCore (.NET 10 NuGet, ConfigureAwait.Fody)"]
        NgLib["@angular-jig/bff-auth (Angular Library)"]
    end

    subgraph Consumer["Consuming Application (Minimal Host Wiring)"]
        Host["Thin ASP.NET Core Host - AddStrictBff + UseStrictBff + MapStrictBff"]
        App["Angular App - provideBffAuth + Standard HttpClient + Route Guards"]
    end

    NetLib -->|"NuGet / Project Reference"| Host
    NgLib -->|"Workspace / npm Package"| App
    Host <-->|"Same-Origin Strict Cookie + X-CSRF: 1"| App
```

### 1. Backend: `StrictBff.AspNetCore` (`.NET 10` NuGet Package)

A consuming ASP.NET Core host wires the complete pipeline — middleware ordering, path normalization, per-request CSP nonces (static & dev-proxy), `/bff/*` endpoints, scoped session KV storage, the guest app token, rate limits, YARP bidirectional hygiene, and SPA fallback — in **three calls**:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddStrictBff(builder.Configuration.GetSection(BffOptions.SectionName))
    // Optional production swaps for multi-pod deployments (defaults to single-node in-memory stores):
    // .AddSessionStore<RedisSessionStore>()
    // .AddAuthTransactionStore<RedisAuthTransactionStore>()
    // .AddRefreshLock<RedisSessionRefreshLock>()
    // .AddJtiReplayCache<RedisJtiReplayCache>()
    .AddGuestUpgradeHandler<MyDomainGuestUpgradeHandler>();

var app = builder.Build();
app.UseStrictBff();
app.MapStrictBff();
app.Run();
```

Key packaging & engineering properties:

- **Configuration-driven**: Typed `Bff:ApiRoutes` (`BffApiPolicy`), `Bff:SessionData:ClientAllowedKeys`, `PublicOrigin`, `SignInErrorPath`, `PostLogoutRedirectPath`, `SpaRootElementTag`, `SpaDevServerUrl`, OIDC settings, and guest policies are all configured cleanly via `BffOptions`.
- **Fail-fast startup validation**: Rejects undefined route policies, invalid `PublicOrigin`, or development placeholder secrets in non-Development environments.
- **Compile-time async weaving (`ConfigureAwait.Fody`)**: Uses `Fody` + `ConfigureAwait.Fody` with `PrivateAssets="all"` (`ContinueOnCapturedContext="false"`) so library async calls avoid synchronization-context deadlocks while emitting **zero** Fody runtime dependencies in the packed NuGet `.nuspec`. Security-sensitive identifiers (`sub`, `sid`, `jti`, base64url tokens, session keys) remain strictly case-sensitive (`Ordinal`), with strong enums and explicit `OrdinalIgnoreCase` reserved for HTTP headers and configuration names.

### 2. Frontend: `@angular-jig/bff-auth` (Angular Library)

Consuming Angular apps keep using standard **`HttpClient`** with relative URLs (`/api/...`) and register **one provider** in `app.config.ts`:

```ts
export const appConfig: ApplicationConfig = {
  providers: [
    provideRouter(routes),
    provideBffAuth({
      signInRoute: '/sign-in',
      protectedPrefixes: ['/bff', '/api'],
    }),
  ],
};
```

- **`bffHttpInterceptor`**: Automatically attaches `withCredentials: true` and `X-CSRF: 1` (including on `GET`) for configured prefixes, never attaches `Authorization` headers, and refreshes session state on unexpected `401` responses.
- **`AuthSessionService`**: Bootstraps via `provideAppInitializer`, exposes read-only Angular signals (`session`, `isAuthenticated`, `isGuest`, `user`, `guestPolicy`), drives `startLogin()`, `continueAsGuest()`, and `logout()`, and provides typed helpers for server-allowlisted client session items (`getSessionItem`, `setSessionItem(key, value)`, `removeSessionItem`).
- **`requireAuthenticatedGuard` / `requireGuestOrAuthGuard`**: Enforce route access and preserve validated `returnUrl` parameters.

---

## Endpoint Guard Matrix

Every route falls into exactly one row below; adding a new route pattern requires an explicit matrix rule before shipping.

| Route | Request Type | Required Checks |
| --- | --- | --- |
| `GET /bff/session`, `POST /bff/guest`, `POST /bff/logout`, `POST /bff/callback/complete`, `GET/PUT/DELETE /bff/session/items/*`, listed `ApiRoutes` (e.g. `/graphql`), `/hubs/*/negotiate` | XHR / fetch | `Sec-Fetch-Site: same-origin`; `Sec-Fetch-Mode: cors` or `same-origin`; `Sec-Fetch-Dest: empty`; `X-CSRF: 1`; exact `Origin` (matching `PublicOrigin` or pinned host) on unsafe methods and whenever `Origin` is present on `GET` |
| Static SPA routes | Navigation | No cookies read, no session writes, per-request CSP nonce stamped on HTML |
| `GET /bff/login` | Same-origin navigation | `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Mode: navigate`, `Sec-Fetch-Dest: document`; per-IP rate limit; per-IP and global pending transaction caps |
| `GET /bff/callback` | Cross-site navigation | Stateless static HTML trampoline, `no-store`, `no-referrer`, strict CSP, query string scrubbed from telemetry |
| `GET /bff/callback.js` | Script | `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Dest: script` |
| `POST /bff/backchannel-logout` | Server to server | Signed `logout_token` (`typ: logout+jwt` when present, JWKS + alg allowlist, `iss`, `aud`, `iat`, `exp`, `events`, no `nonce`, `sub` and/or `sid`, `jti` replay cache), rate limit, body size cap |
| `/hubs/*` WebSocket upgrade | WebSocket | Mandatory exact `Origin`; `Sec-Fetch-Site: same-origin`; `Sec-Fetch-Mode: websocket`; valid session cookie. SignalR restricted to WebSockets so no `EventSource` exemption is needed |
| File downloads & images under `/api/*` | XHR / fetch | Fetched as a blob under the XHR guard. Where a browser navigation is unavoidable, a guarded `POST /bff/download-ticket` mints a single-use, session-bound URL with a 30-second TTL |

Server-sent streams use `fetch` with a `ReadableStream` rather than `EventSource` so they remain under the XHR guard.

---

## Logout

- **RP-initiated logout (`POST /bff/logout`)**: Guarded XHR. Deletes the session from the store, clears `__Host-Http-bff_session`, revokes the refresh token via RFC 7009, closes active SignalR connections for that session, and returns the IdP `end_session_endpoint` URL.
- **Zero `id_token_hint`**: The end-session URL carries `client_id`, `post_logout_redirect_uri` (pointing to a static SPA route), and optional `logout_hint`, never `id_token_hint`. Where an IdP prompts for confirmation without `id_token_hint`, that prompt is the accepted UX trade-off to uphold zero tokens in browser URLs and history.
- **Back-channel logout (`POST /bff/backchannel-logout`)**: Validates signature against cached JWKS with an explicit algorithm allowlist, checks `typ: logout+jwt` (when present), `iss`, `aud`, `iat`, `exp`, the back-channel logout `events` claim, absence of `nonce`, and presence of `sub`, `sid`, or both. Sessions are indexed independently by `sub` and by `sid`, so `sid`-only, `sub`-only, and `(sub, sid)` logout tokens all revoke matching sessions cleanly. A `jti` replay cache blocks token reuse, and unknown-`kid` JWKS refetches are throttled.
- **Live SignalR connections**: Periodically re-validate session liveness so a revoked session cannot hold an open socket.

---

## Hardening & Operational Details

**Token endpoint & IdP configuration**
- The BFF is a confidential client in every environment (RFC 10017 section 6.1): it will not start without `Bff:Oidc:ClientSecret`, injected from Key Vault or the runtime environment and never committed in base `appsettings.json`. The development placeholder secret and `RequireHttpsMetadata = false` are rejected at startup outside Development. `private_key_jwt` is a follow-up with one place to plug in.
- The IdP enforces PKCE `S256` and exact redirect URI matching, and allows `client_credentials` on the BFF client for the guest app token (ADR-0004).
- The BFF validates the `id_token` and, where supported by the IdP, the RFC 9207 `iss` callback parameter.

**Session store & resilience**
- Session records are keyed by `SHA-256(sessionId)` — never the raw cookie value.
- Sessions enforce both an idle timeout and an absolute lifetime (starting point: 30 minutes idle, 12 hours absolute; neither exceeds the refresh token lifetime).
- All session mutations (sliding extension, guest-written promotion, token refresh, KV item updates) run atomically with monotonic versioning so parallel requests cannot clobber each other.
- Only `invalid_grant` from a refresh ends a session. Any other refresh failure keeps it: the current access token is used while still valid, otherwise the call gets `503 token_refresh_unavailable` with `Retry-After`, which the SPA does not treat as a sign-out.
- Server-side sessions are kept at every scale for immediate revocation, a deliberate deviation from RFC 10017's small-scale recommendation (ADR-0001).
- In multi-pod production deployments (e.g., AKS), the Data Protection key ring is persisted and shared across pods (e.g., Azure Blob Storage encrypted with Key Vault) and rotated on schedule; unreadable legacy ciphertext degrades gracefully to `401 session_expired`.
- Every interactive login mints a fresh 256-bit `sessionId` and deletes the previous session; two authenticated identities are never merged.

**Guest sessions & abuse limits**
- Rate limits and pending-login caps partition clients by IPv4 address or IPv6 `/64` using `ForwardedHeaders` configured with trusted `KnownProxies` / `KnownNetworks` only.
- `POST /bff/guest` and `GuestAutoCreate` share the same guest-creation rate limiter and an $O(1)$-tracked global cap on live guest sessions.
- Pending `AuthTransaction` records expire after **5 minutes** and enforce both a per-IP cap (default: 10) and a global cap (default: 50,000) so a small botnet cannot exhaust login capacity for legitimate users.
- Guest IDs carry at least 128 bits of cryptographic randomness.

**Guest upgrade**
- At callback completion, the BFF re-verifies that the presented guest cookie still matches `prevGuestId`; if not, the guest merge is skipped.
- Merged guest data passes the exact same validation rules and size limits as directly submitted user data.

**Caching, hosts & transport**
- `Cache-Control: no-store` on `/bff/*`, `/api/*`, custom `ApiRoutes`, and the callback trampoline; CDN / edge layers bypass these paths and never cache responses containing `Set-Cookie`.
- `Strict-Transport-Security: max-age=31536000; includeSubDomains; preload`.
- Base `appsettings.json` pins `AllowedHosts` (never wildcard `*` in production), and `Bff:PublicOrigin` pins the canonical scheme + host used for `Origin` verification and OIDC `redirect_uri` / `post_logout_redirect_uri`.

**`returnUrl` validation & sanitized logging**
- `returnUrl` must start with a single `/` and rejects `//`, `/\`, encoded backslashes (`%5C`), tabs, newlines, and control characters (raw or percent-encoded).
- `/bff/callback` query strings (`code`, `state`) are scrubbed from `Activity.Current` telemetry tags as well as access/proxy logs.
- Token-exchange errors log only the HTTP status code and parsed OAuth `error` code — never raw IdP response bodies.

---

## Automated Security Guardrails & Keycloak E2E CI

CI enforces three automated layers so regressions cannot silently weaken the security posture:

1. **Static security guardrails (every PR)**: Fails immediately on `SameSite=Lax`/`None`, `HttpOnly=false`, `Secure=false`, CORS middleware, `ValidateAudience = false` or disabled JWT checks, `'unsafe-inline'` in `script-src`/`style-src-elem`, `'unsafe-eval'`, `id_token_hint`, unsigned `X-Bff-Guest-Id`, direct cookie writes outside `BffCookieService`, unannotated BFF endpoints, or `localStorage`/`sessionStorage`/`document.cookie`/`Authorization` headers in `@angular-jig/bff-auth`.
2. **In-process `SecurityInvariant` tests, packaging checks & Chromium CSP nonce gate (every PR)**: Exercises every security invariant against an in-process OIDC IdP (route policy fail-closed checks, `ServerOnly` vs `Client` KV isolation, concurrent atomic writes, `GuestAutoCreate` rate limits, per-IP pending login caps, `sid`-only back-channel logout, custom-route CSRF, token-unprotect recovery), validates NuGet packaging (`dotnet pack` with zero leaked Fody runtime deps) and Angular library compilation (`tsc`), and renders every built SPA route through the BFF in headless Chromium to assert distinct per-request CSP nonces and zero `securitypolicyviolation` events.
3. **Path-filtered real Keycloak E2E workflow (runs whenever BFF or auth packages change)**: Launches Keycloak 26 in Docker (`http://localhost:8080`) alongside `BffHost` (`https://127.0.0.1:5001`) and `SampleDownstreamApi` (`http://127.0.0.1:5002`) so Chromium exercises a **genuinely cross-site** OAuth redirect with `SameSite=Strict` cookies end-to-end: anonymous boot → lazy guest creation → protected route redirect → interactive Keycloak PKCE login → trampoline completion → rotated session cookie → downstream private user-claim & role-gated APIs → deep-link reload → zero-`id_token_hint` logout and zero browser tokens.

---

## How This Protects Against Attack Vectors

| Attack Vector / Pattern | Protection Mechanism |
| --- | --- |
| **XSS Token / Credential Theft** | OAuth tokens never enter browser JS, DOM, URLs, or Web Storage; session ID is `HttpOnly`; logout omits `id_token_hint`. XSS cannot exfiltrate replayable tokens. |
| **XSS Session Riding & State Tampering** | Contained by per-request nonced CSP (`ngCspNonce`, zero `'unsafe-eval'`, `script-src-attr 'none'`), short idle timeouts, and strict `ServerOnly` vs `Client` KV namespace isolation with BFF-config-owned write modes and deny-by-default client key allowlists. |
| **Cross-Site Request Forgery (CSRF)** | `SameSite=Strict` cookies + mandatory `X-CSRF: 1` + Fetch Metadata checks + exact `Origin` validation + disabled CORS + route-metadata enforcement covering custom `ApiRoutes`. |
| **Cross-Site WebSocket Hijacking** | Mandatory exact `Origin` and `Sec-Fetch-Site: same-origin` on WebSocket upgrade; `Strict` cookie is withheld on cross-site handshakes. |
| **Login CSRF** | `POST /bff/callback/complete` verifies the `Strict` per-transaction cookie against the server-side `AuthTransaction` in constant time. |
| **Auth Code Interception & Replay** | PKCE `S256` with server-only `code_verifier`, confidential client authentication at `/token`, atomic single-use transactions, `no-referrer`, `no-store`, history scrubbing, and telemetry/log query scrubbing. |
| **Session Fixation (Guest → User)** | Every login mints a new 256-bit `sessionId` and deletes the previous session record. |
| **Guest Data Poisoning on Upgrade** | Guest cookie is re-verified against `prevGuestId`; merged guest data undergoes full server-side validation. |
| **Misconfigured Route Policy Exposure** | Strongly typed `BffApiPolicy` enum validated at startup with an exhaustive fail-closed `switch` (`default` → `AuthenticatedOnly`). |
| **Downstream Audience / Client-Credentials Confusion** | Per-audience downstream tokens; APIs enforce `ValidateAudience = true`, `azp`, `sub`, and role policies; user endpoints refuse the BFF's app token (`sub == azp`). |
| **Concurrent Write Clobbering & Refresh Rollback** | Atomic versioned session mutations (`BffSession.Version`) plus per-session single-flight refresh locking prevent parallel requests from erasing `WriteOnce` keys or rolling back rotated refresh tokens. |
| **Subdomain Cookie Tossing / Takeover** | `__Host-Http-` prefix; exact-name cookie reads with duplicate rejection; `same-site` requests rejected. |
| **Cookie Planting via Downstream API** | YARP strips `Set-Cookie` from all proxied downstream responses. |
| **Open Redirect on Login** | `returnUrl` validated at `/bff/login`, stored server-side, and origin-checked again in the static trampoline script. |
| **Clickjacking / UI Redressing** | `frame-ancestors 'none'` and `X-Frame-Options: DENY` on all HTML responses. |
| **Direct URL-Bar / Cross-Site JSON Probing** | `X-CSRF: 1` and `Sec-Fetch-Dest: empty` block direct navigation, `<img>`, `<script>`, and `<iframe>` inclusion. |
| **Guard Bypass via Path Tricks** | Guard middleware and YARP share one normalized path across `/bff`, `/api`, and custom `ApiRoutes`; ambiguous encodings are rejected. |
| **Shared-Cache Session Leakage** | `Cache-Control: no-store` on all dynamic endpoints; CDN bypass; never cache `Set-Cookie` responses. |
| **Session-Store & Login-Queue Exhaustion** | Zero session writes on read-only routes; shared `/64`-aware rate limits across `POST /bff/guest` and `GuestAutoCreate`; $O(1)$ live-guest cap; 5-minute transaction TTL with per-IP and global pending-login caps; bounded dev-proxy HTML buffer. |
| **Session Store Disclosure** | Records keyed by `SHA-256(sessionId)`; tokens encrypted with per-session `IDataProtector` purpose; key ring stored outside the session store. |
| **Downstream Identity Spoofing** | Inbound identity headers stripped; guests reach APIs only as the BFF itself, through its client-credentials token. |
| **Forged or Replayed Back-Channel Logout** | Full `logout_token` verification (`typ: logout+jwt`, JWKS + alg allowlist, `events`, no `nonce`), `jti` replay cache, throttled JWKS refresh. |
| **Zombie Sessions After IdP Logout / Compromise** | Immediate server-side session deletion, RFC 7009 refresh revocation, back-channel logout indexed independently by both `sub` and `sid`, SignalR teardown and periodic re-checks. |
| **Host Header Poisoning & Secret Leakage** | Pinned `AllowedHosts` and `PublicOrigin`; dev secrets isolated to `appsettings.Development.json` with production startup guards; OIDC error bodies stripped from logs. |
| **Copy-Paste Security Drift Across Apps** | Packaged `StrictBff.AspNetCore` and `@angular-jig/bff-auth` libraries backed by automated static guardrails, `SecurityInvariant` tests, and real Keycloak E2E CI. |

---

## Production Rollout Checklist

1. **Multi-pod distributed backing stores**: Register distributed implementations for `ISessionStore`, `IAuthTransactionStore`, `ISessionRefreshLock`, and `IJtiReplayCache` (e.g., Redis) and configure a shared, Key Vault-encrypted Data Protection key ring.
2. **Ingress & proxy alignment**: Configure `ForwardedHeaders` with exact `KnownProxies` / `KnownNetworks`, set `Bff:PublicOrigin` and pinned `AllowedHosts`, bypass CDN caching for `/bff/*` and `/api/*`, and confirm ingress handling of `__Host-Http-` cookies.
3. **Production IdP verification**: Confirm `logout_hint` behavior without `id_token_hint`, per-audience token exchange (RFC 8693) or resource-scoped tokens, and `private_key_jwt` client authentication.
4. **Capacity tuning & browser hardening follow-ups**: Tune session timeouts, guest TTLs, per-IP login caps, and global caps against production traffic, and enable Trusted Types (`require-trusted-types-for 'script'`) + third-party SRI once SPA sinks are audited.
