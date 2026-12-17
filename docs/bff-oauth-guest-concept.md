# Concept: Single-Origin BFF for OAuth (PKCE) & Guest Sessions (v2, hardened)

## Overview

A single-origin **Backend-for-Frontend (BFF)** (ASP.NET Core `.NET 10` + YARP) serves the Angular SPA, terminates all OAuth 2.0 / OIDC flows on the server, and translates an opaque **`SameSite=Strict` `HttpOnly` session cookie** into downstream API credentials. The browser **never** sees an OAuth token (`access_token`, `refresh_token`, `id_token`) or PKCE secret (`code_verifier`). This includes logout: the BFF does not send `id_token_hint` through the browser (see Logout).

Both **authenticated users** (interactive Authorization Code + PKCE) and **guest users** (**lazy** or **eager** session creation) share one server-side session model without weakening cookie security or exposing BFF JSON endpoints to cross-origin callers.

**Built for drop-in reuse.** Rather than asking every application team to copy-paste security-critical OAuth, cookie, CSP-nonce, and reverse-proxy plumbing, the architecture is packaged as two drop-in libraries — **`StrictBff.AspNetCore`** (`.NET 10` NuGet package) and **`@angular-jig/bff-auth`** (Angular library). Consuming apps wire both sides in a few lines, keep using standard Angular `HttpClient`, and inherit every security invariant and CI guardrail by default.

**Scope of the guarantee.** This design removes token theft and cross-site request forgery as attack classes. It does not remove XSS: script running in the SPA origin can still issue same-origin requests that pass every guard for as long as the tab is open. XSS is contained by the SPA hardening pillar below, not by the cookie or header checks.

---

## What Changed From v1

| # | Change | Reason |
| --- | --- | --- |
| 1 | Logout no longer uses `id_token_hint` | It put the `id_token` in a browser URL, contradicting the zero-token claim |
| 2 | XSS claim narrowed; per-request CSP nonces (`ngCspNonce`) shipped, Trusted Types & SRI tracked | Sec-Fetch and `X-CSRF` do nothing against same-origin script |
| 3 | "Bot-safe" removed from eager guest mode; limits and caps defined | Headless browsers run the boot initializer |
| 4 | `GET /bff/login` transactions get a TTL and a cap | It allocates a store record per hit |
| 5 | YARP strips `Set-Cookie` from downstream responses; path normalization rule added | A downstream API could plant the session cookie; guard and proxy could disagree on the path |
| 6 | Explicit guard rules for SignalR, streaming and downloads | They cannot satisfy the XHR guard and would otherwise get ad hoc exemptions |
| 7 | `Cache-Control: no-store` and CDN bypass | Cached session or `Set-Cookie` responses leak across users |
| 8 | Per-audience downstream tokens | One token for every API lets a compromised API replay it against the others |
| 9 | Guest identity is always a signed JWT; `X-Bff-Guest-Id` variant removed | The header was an unsigned assertion |
| 10 | Guest upgrade validates merged data and re-checks the guest cookie | Guest data is attacker-influenced on shared devices |
| 11 | Session store keyed by hash; timeouts, distributed lock, shared key ring | Store reads must not yield live cookies; AKS runs multiple pods |
| 12 | Back-channel logout validation spelled out | Unauthenticated internet-facing endpoint |
| 13 | Token endpoint client authentication and `id_token` validation stated | Previously implicit |
| 14 | Smaller fixes: `returnUrl` rules, log scrubbing, `Origin` rule, HSTS, per-transaction cookie name, cookie parsing | See Hardening Details |
| 15 | Packaged as `StrictBff.AspNetCore` + `@angular-jig/bff-auth` with path-filtered Keycloak E2E CI | Makes adopting the hardened pattern trivial across apps and proves the real cross-site flow on every package change |

---

## High-Level Architecture

```mermaid
flowchart LR
    subgraph Browser["Browser (Angular SPA + @angular-jig/bff-auth)"]
        SPA["Angular SPA - Standard HttpClient, zero tokens in JS or storage"]
        Jar["Cookie Jar - __Host-bff_session Strict HttpOnly"]
    end

    subgraph BFF["BFF Host (StrictBff.AspNetCore on .NET 10 + YARP)"]
        Guard["UI Guard - Path Norm, Nonced CSP, Sec-Fetch, X-CSRF, Origin, Rate Limits"]
        Auth["Auth Endpoints - /bff/*"]
        Proxy["YARP Proxy - /api/* and /hubs/*"]
        Store[("Session Store - Hashed keys, Encrypted Tokens, Guest Data")]
    end

    IdP["OIDC Identity Provider (Interactive PKCE)"]
    API["Downstream APIs"]

    Browser <-->|"HTTPS same-origin + Strict Cookie + X-CSRF"| Guard
    Guard --> Auth
    Guard --> Proxy
    Auth <--> Store
    Auth <-->|"Back-channel /token, /revoke, JWKS (client authenticated)"| IdP
    Browser -.->|"302 Interactive Login and Logout (no tokens in URL)"| IdP
    Proxy <--> Store
    Proxy -->|"Per-audience User JWT or Signed Guest JWT (request cookies stripped)"| API
    API -->|"Response (Set-Cookie stripped)"| Proxy
```

---

## Interactive PKCE Login, Strict-Cookie Trampoline & Guest Upgrade

Because every cookie is `SameSite=Strict`, browsers withhold cookies on the cross-site `302` callback from the IdP. Rather than weakening any cookie to `SameSite=Lax`, `GET /bff/callback` serves a minimal static HTML trampoline whose same-origin script completes the exchange via `POST /bff/callback/complete`, where the browser does attach the Strict transaction cookie.

```mermaid
sequenceDiagram
    participant SPA as Browser (Angular SPA)
    participant BFF as BFF Host
    participant Store as Session & Tx Store
    participant IdP as OIDC IdP

    SPA->>BFF: Same-origin GET /bff/login?returnUrl=/app (carries Guest cookie if present)
    BFF->>Store: Save AuthTransaction (state, txKey, code_verifier, nonce, prevGuestId, validated returnUrl, 10 min TTL)
    BFF-->>SPA: 302 to IdP /authorize + Set-Cookie __Host-bff_tx_{txKey} (Strict, HttpOnly)

    SPA->>IdP: Interactive login (PKCE S256)
    IdP-->>SPA: 302 to /bff/callback?code=...&state=...
    SPA->>BFF: Cross-site GET /bff/callback (Strict cookies withheld by browser)
    BFF-->>SPA: 200 static trampoline + /bff/callback.js (no-store, no-referrer, strict CSP)

    SPA->>BFF: Same-origin POST /bff/callback/complete, code and state in body, X-CSRF: 1
    BFF->>Store: Atomic consume AuthTransaction by state, verify __Host-bff_tx_{txKey} in constant time
    BFF->>IdP: Back-channel POST /token (code + code_verifier + client authentication)
    IdP-->>BFF: access_token, refresh_token, id_token
    BFF->>BFF: Validate id_token (iss, aud, exp, nonce, alg allowlist)
    BFF->>Store: Mint NEW sessionId, encrypt tokens, validated Guest merge, delete old Guest
    BFF-->>SPA: 200 stored returnUrl + Set-Cookie __Host-bff_session (Strict) + clear tx cookie
    SPA->>SPA: window.location.replace(returnUrl) after same-origin check
```

Trampoline rules:

- The HTML and script are static. Nothing from the query string, including `error` and `error_description`, is written into the DOM.
- Headers: `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, and `Content-Security-Policy: default-src 'none'; script-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`.
- The transaction cookie name carries a non-secret `txKey` so two tabs can log in at the same time without overwriting each other.
- Any attempt with a given `state`, successful or not, consumes the transaction.
- `returnUrl` comes from the stored transaction, never from the completion request. The script resolves it with `new URL(returnUrl, location.origin)` and navigates only if the origin matches.

---

## Core Design Pillars

1. **Zero tokens in the browser.** Tokens are encrypted at rest in the session store (`IDataProtector`, per-session purpose string) and attached by YARP. Concurrent requests share a per-session **single-flight refresh lock** so Refresh Token Rotation never triggers reuse detection. On AKS this lock is distributed (for example Redis) with a TTL, since requests land on different pods.

2. **100% `SameSite=Strict` `__Host-` cookies.** Every cookie uses `__Host-` + `HttpOnly; Secure; SameSite=Strict; Path=/`. External deep links still work because `index.html` is static and Angular's post-boot `GET /bff/session` call is same-origin. The BFF reads only the exact cookie names and rejects requests carrying duplicates of them.

3. **Lazy and eager guest sessions with bounded allocation.** `GET /`, static assets and `GET /bff/session` are read-only and never allocate sessions. `GET /bff/session` advertises `guestPolicy` (`lazy` or `eager`). In `eager` mode Angular's boot initializer calls `POST /bff/guest`; in `lazy` mode a guest session is minted only on explicit user action or a guest write. Eager mode filters crawlers that do not run JavaScript, not headless browsers, so allocation is bounded by the limits in Hardening Details. Authenticated sessions calling `POST /bff/guest` receive `409 Conflict`. Downstream APIs always receive a short-lived **BFF-signed guest JWT** with its own issuer and audience, never a user token and never an unsigned header.

4. **UI-only endpoint enforcement.** Every route falls into exactly one row of the Endpoint Guard Matrix below. CORS is disabled. Requests missing Fetch Metadata headers fail closed. New route types need a new row in the matrix before they ship.

5. **SPA hardening against XSS (verified with per-request CSP nonces).** The BFF stamps a fresh 128-bit cryptographic nonce per request onto `index.html` (`<app-root ngCspNonce="...">`) and emits `Content-Security-Policy: default-src 'self'; script-src 'self' 'nonce-...'; script-src-attr 'none'; style-src-elem 'self' 'nonce-...'; style-src-attr 'unsafe-inline'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'` — zero `'unsafe-eval'`, zero inline scripts or event handlers, and zero un-nonced `<style>` blocks (with `style-src-attr` explicitly scoped for UI-library CSS-variable attributes). Trusted Types (`require-trusted-types-for 'script'`) and third-party SRI audits are tracked as production follow-up items.

6. **Proxy hygiene in both directions.** Inbound, YARP strips `Cookie`, `Authorization`, `X-Bff-*`, `X-Guest-*` and client-supplied `Forwarded` / `X-Forwarded-*` headers before attaching credentials. Outbound, it strips `Set-Cookie` from every downstream response. The guard and YARP evaluate the same normalized path; requests with encoded slashes, backslashes, dot segments or double slashes are rejected before routing.

7. **Least-privilege downstream tokens.** Each YARP cluster receives a token whose audience is that API only, obtained through token exchange (RFC 8693) or resource-scoped access tokens. Tokens are attached only to allowlisted clusters. If the IdP cannot issue per-audience tokens, this is recorded as an accepted risk and every API must validate `aud`.

---

## Drop-In Library Packaging (Why Adoption Is Easy)

Security architectures fail in practice when every team has to re-implement middleware ordering, cookie flags, CSRF headers, PKCE state machines, YARP header stripping, and CSP nonce injection by hand. Packaging the entire design into two thin, opinionated libraries makes adopting the hardened model a **5-minute integration** and keeps the security invariants in one audited place:

```mermaid
flowchart TB
    subgraph Packages["Reusable Drop-In Libraries"]
        NetLib["StrictBff.AspNetCore (.NET 10 NuGet)"]
        NgLib["@angular-jig/bff-auth (Angular Library)"]
    end

    subgraph Consumer["Any Consuming App (Minimal Host Wiring)"]
        Host["Thin ASP.NET Core Host - AddStrictBff + UseStrictBff + MapStrictBff"]
        App["Angular App - provideBffAuth + Standard HttpClient + Route Guards"]
    end

    NetLib -->|"NuGet / Project Reference"| Host
    NgLib -->|"Workspace / npm Package"| App
    Host <-->|"Same-Origin Strict Cookie + X-CSRF"| App
```

### 1. Backend: `StrictBff.AspNetCore` (`.NET 10` NuGet Package)

A consuming ASP.NET Core host wires the entire BFF — middleware ordering, path normalization, per-request CSP nonces, `/bff/*` endpoints, signed Guest JWTs, rate limits, YARP bidirectional hygiene, and SPA fallback — in **three calls**:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddStrictBff(builder.Configuration.GetSection(BffOptions.SectionName))
    // Optional production swaps (defaults to single-node in-memory stores):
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

Downstream API routes (`Bff:ApiRoutes`), `SignInErrorPath`, `PostLogoutRedirectPath`, `SpaRootElementTag`, OIDC authority/client settings, and guest policies are all configuration-driven.

### 2. Frontend: `@angular-jig/bff-auth` (Angular Library)

Consuming Angular apps keep using standard **`HttpClient`** with relative URLs (`/api/...`) and add **one provider** in `app.config.ts`:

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

- **`bffHttpInterceptor`** automatically attaches `withCredentials: true` and `X-CSRF: 1` (including on `GET`) for matching prefixes, never touches `Authorization` headers, and refreshes session state on unexpected `401`s.
- **`AuthSessionService`** bootstraps on app startup via `provideAppInitializer`, exposes read-only Angular signals (`session`, `isAuthenticated`, `isGuest`, `user`, `guestPolicy`), and drives `startLogin()`, `continueAsGuest()`, and `logout()`.
- **`requireAuthenticatedGuard` / `requireGuestOrAuthGuard`** protect routes cleanly and preserve `returnUrl`.

---

## Endpoint Guard Matrix

| Route | Request type | Required checks |
| --- | --- | --- |
| `GET /bff/session`, `POST /bff/guest`, `POST /bff/logout`, `POST /bff/callback/complete`, `/api/*`, `/hubs/*/negotiate` | XHR / fetch | `Sec-Fetch-Site: same-origin`; `Sec-Fetch-Mode: cors` or `same-origin`; `Sec-Fetch-Dest: empty`; `X-CSRF: 1`; exact `Origin` on unsafe methods, and matching `Origin` whenever the header is present on a `GET` |
| Static SPA routes | Navigation | No cookies read, no session writes |
| `GET /bff/login` | Same-origin navigation | `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Mode: navigate`, `Sec-Fetch-Dest: document`; rate limit; transaction cap |
| `GET /bff/callback` | Cross-site navigation | Stateless static body, `no-store`, strict CSP |
| `GET /bff/callback.js` | Script | `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Dest: script` |
| `POST /bff/backchannel-logout` | Server to server | Signed `logout_token` (see Logout), rate limit, body size cap |
| `/hubs/*` WebSocket upgrade | WebSocket | Mandatory exact `Origin`; `Sec-Fetch-Site: same-origin`; `Sec-Fetch-Mode: websocket`; valid session cookie. SignalR is restricted to the WebSockets transport so no `EventSource` exemption is needed |
| File downloads and images under `/api/*` | XHR / fetch | Fetched as a blob under the XHR guard. Where a real navigation is unavoidable, a guarded `POST /bff/download-ticket` returns a single-use URL bound to the session with a 30 second lifetime |

Server-sent streams use `fetch` with a readable stream, not `EventSource`, so they stay under the XHR guard.

---

## Logout

- `POST /bff/logout` is a guarded XHR. The BFF deletes the session, revokes the refresh token (RFC 7009), closes that session's SignalR connections and returns the IdP end-session URL.
- The end-session URL carries `client_id`, `post_logout_redirect_uri` and, where the IdP supports it, `logout_hint`. It does **not** carry `id_token_hint`. Some IdPs show a logout confirmation prompt without the hint; that is the accepted cost.
- `post_logout_redirect_uri` points at a static SPA route.
- `POST /bff/backchannel-logout` validates the `logout_token`: signature against cached JWKS with an algorithm allowlist, `iss`, `aud`, `iat`, `exp`, the back-channel logout `events` claim, absence of `nonce`, and presence of `sub` or `sid`. A `jti` cache rejects replays. JWKS refetches triggered by an unknown `kid` are throttled.
- Live SignalR connections re-check the session periodically so a revoked session cannot keep a socket open.

---

## Hardening Details

**Token endpoint and IdP configuration**

- The BFF is a confidential client using `private_key_jwt` (or a secret held in Key Vault).
- The IdP enforces PKCE `S256` and exact redirect URI matching for this client.
- The BFF validates the `id_token` and, where the IdP supports RFC 9207, the `iss` response parameter.

**Session store**

- Records are keyed by `SHA-256(sessionId)`, never the raw ID.
- Sessions have an idle timeout and an absolute lifetime (starting point: 30 minutes idle, 12 hours absolute; neither may exceed the refresh token lifetime).
- The Data Protection key ring is shared across pods (Azure Blob Storage, protected by Key Vault) and rotated.
- A new `sessionId` is minted on every login, including when an already authenticated session logs in again. The previous session is deleted and nothing is merged between two user identities.

**Guest sessions and allocation limits**

- Rate limits are keyed by IPv4 address or IPv6 `/64`. Client IP comes from `ForwardedHeaders` configured with known proxies only.
- Global caps apply to live guest sessions and pending `AuthTransaction` records. Transactions expire after 10 minutes.
- A guest session that has never been written to expires quickly (starting point: 30 minutes) and is extended on first write.
- Guest IDs are at least 128 bits of randomness.

**Guest upgrade**

- At completion the BFF checks that the guest cookie still equals `prevGuestId`. If not, it skips the merge.
- Merged guest data passes the same validation and limits as data submitted by the user directly.

**Caching and transport**

- `Cache-Control: no-store` on `/bff/*`, `/api/*` and the trampoline. Any CDN or Front Door layer bypasses these paths and never caches a response with `Set-Cookie`.
- `Strict-Transport-Security: max-age=31536000; includeSubDomains; preload`.

**`returnUrl` validation**

- Must start with a single `/`. Rejected: `//`, `/\`, encoded backslash (`%5C`), tabs, newlines and other control characters, in raw or encoded form.

**Logging**

- Query strings on `/bff/callback` are removed from access logs, proxy logs and Application Insights telemetry.

---

## Automated Security Guardrails & Keycloak E2E CI

To prevent regressions from weakening the security model over time, CI enforces three automated layers:

1. **Static security guardrails (every PR).** Fails immediately if any change introduces `SameSite=Lax`/`None`, `HttpOnly=false`, `Secure=false`, CORS, disabled JWT checks, `'unsafe-inline'` in `script-src`/`style-src-elem`, `'unsafe-eval'`, `id_token_hint`, unsigned `X-Bff-Guest-Id`, direct cookie writes outside `BffCookieService`, an unannotated BFF endpoint, or `localStorage`/`sessionStorage`/`document.cookie`/`Authorization` headers in `@angular-jig/bff-auth`.
2. **In-process `SecurityInvariant` tests + real Chromium CSP nonce gate (every PR).** Verifies every backend security invariant against an in-process OIDC IdP, checks NuGet packaging (`dotnet pack`) and Angular library typechecking (`tsc`), and renders the built SPA through the BFF in headless Chromium to assert distinct per-request CSP nonces and zero `securitypolicyviolation` events.
3. **Path-filtered real Keycloak E2E workflow (runs only when auth/BFF packages change).** Spins up Keycloak in Docker (`http://localhost:8080`) against the BFF (`https://127.0.0.1:5001`) and downstream API (`http://127.0.0.1:5002`) so Chromium exercises a **genuinely cross-site** OAuth redirect with `SameSite=Strict` cookies: anonymous boot → lazy guest creation → protected route redirect → interactive Keycloak PKCE login → trampoline completion → rotated session cookie → downstream private user-claim assets → deep-link reload → logout with zero `id_token_hint` and zero browser tokens.

---

## How This Protects Against Attack Vectors

| Attack Vector / Pattern | Protection Mechanism |
| --- | --- |
| **XSS Token / Credential Theft** | Tokens never reach browser JS or Web Storage; the session ID is `HttpOnly`; logout sends no `id_token_hint`. XSS cannot exfiltrate replayable tokens. |
| **XSS Session Riding** | Not prevented by cookies or headers. Reduced by per-request nonced CSP (`ngCspNonce`, zero `'unsafe-eval'`, `script-src-attr 'none'`), Trusted Types, self-hosted or SRI-pinned scripts, and short idle timeouts. |
| **Cross-Site Request Forgery (CSRF)** | `SameSite=Strict` cookies + mandatory `X-CSRF: 1` + Fetch Metadata checks + `Origin` rule from the guard matrix + CORS disabled. |
| **Cross-Site WebSocket Hijacking** | Mandatory exact `Origin` and `Sec-Fetch-Site: same-origin` on the upgrade; Strict cookie is not sent on cross-site handshakes. |
| **Login CSRF** | `POST /bff/callback/complete` verifies the Strict per-transaction cookie against the server-side `AuthTransaction` in constant time. |
| **Auth Code Interception & Replay** | PKCE `S256` with server-only `code_verifier`, client authentication at the token endpoint, single-use transactions, `no-referrer`, `no-store`, history scrubbing and log scrubbing. |
| **Session Fixation (Guest → User)** | Every login mints a new 256-bit `sessionId` and deletes the previous record. |
| **Guest Data Poisoning on Upgrade** | Guest cookie re-checked against `prevGuestId`; merged data validated as untrusted input. |
| **Subdomain Cookie Tossing / Takeover** | `__Host-` prefix; exact-name cookie reads with duplicate rejection; `same-site` requests rejected. A sibling subdomain can still evict cookies by overflowing the jar, which forces a logout but grants nothing. |
| **Cookie Planting via Downstream API** | YARP strips `Set-Cookie` from all proxied responses. |
| **Open Redirect on Login** | `returnUrl` validated at login, stored server-side, and origin-checked again in the trampoline script. |
| **Clickjacking / UI Redressing** | `frame-ancestors 'none'` and `X-Frame-Options: DENY` on all HTML responses. |
| **Direct URL-Bar / Cross-Site JSON Probing** | `X-CSRF: 1` and `Sec-Fetch-Dest: empty` block navigation, `<img>`, `<script>` and `<iframe>` inclusion. |
| **Guard Bypass via Path Tricks** | Guard and YARP share one normalized path; ambiguous encodings are rejected. |
| **Shared-Cache Session Leakage** | `no-store` on all dynamic routes; CDN bypass; no caching of `Set-Cookie` responses. |
| **Refresh Token Reuse Revocation (Concurrency DoS)** | Distributed per-session single-flight refresh lock with double-check re-read. |
| **Session-Store Exhaustion** | No session writes on read-only routes; `/64`-aware rate limits; global caps; short TTLs for pending transactions and untouched guests; optional edge bot challenge. |
| **Session Store Disclosure** | Keys are hashes of session IDs; tokens encrypted with a per-session purpose; key ring held outside the store. |
| **Downstream Identity Spoofing** | Inbound identity headers stripped; guests identified only by a BFF-signed JWT with its own issuer and audience. |
| **Lateral Token Replay Between APIs** | Per-audience downstream tokens; APIs validate `aud`. |
| **Forged or Replayed Back-Channel Logout** | Full `logout_token` validation, `jti` replay cache, throttled JWKS refresh. |
| **Zombie Sessions After IdP Logout / Compromise** | Immediate server-side deletion, RFC 7009 revocation, back-channel logout indexed by `(sub, sid)`, SignalR connections closed and periodically re-checked. |
| **Copy-Paste Security Drift Across Apps** | Shared `StrictBff.AspNetCore` and `@angular-jig/bff-auth` libraries plus automated static guardrails, invariant tests, and path-filtered Keycloak E2E CI. |

---

## Open Items To Confirm

1. Whether the production IdP supports `logout_hint` and how its UX behaves without `id_token_hint` (Keycloak 26 shows a clean logout confirmation prompt).
2. Whether the production IdP supports token exchange or resource-scoped tokens for per-audience downstream credentials.
3. Kestrel's handling of malformed or duplicate cookie names carrying the `__Host-` prefix under the target ingress/proxy layer.
4. Timeout values, guest TTLs and global caps, which are starting points to tune against real traffic.
