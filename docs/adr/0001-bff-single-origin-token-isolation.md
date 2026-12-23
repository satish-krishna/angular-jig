# ADR-0001: Single-Origin `.NET 10` BFF with Backend-Only Token Isolation

Status: Proposed (v2 hardened)
Date: 2026-12-17

## Context

`angular-jig` is a browser-based Angular 22 SPA that needs to authenticate human users through interactive OAuth 2.0 / OIDC Authorization Code Flow with PKCE (`S256`) and call downstream APIs without exposing OAuth tokens (`access_token`, `refresh_token`, `id_token`) or PKCE secrets (`code_verifier`) to browser JavaScript — including during logout.

Running an OAuth public client inside the browser puts bearer tokens in JavaScript memory or Web Storage where any XSS vulnerability yields replayable credentials usable from an attacker's infrastructure. Relying on silent iframe renewal breaks under third-party cookie restrictions. Conversely, storing encrypted tokens directly inside an authentication cookie hits 4 KB browser limits, prevents back-channel revocation, and cannot coordinate Refresh Token Rotation across concurrent SPA requests.

**Scope of the guarantee**: Backend-only token isolation removes token theft and CSRF as attack classes, but does not remove XSS session riding while a tab is open. XSS is contained separately by SPA hardening (per-request CSP nonces, so no `'unsafe-inline'` for scripts or `<style>` elements, with one inline allowance for style attributes described in decision 6; Trusted Types evaluation is tracked as follow-up).

## Decision

Introduce an ASP.NET Core (`.NET 10` / `net10.0`) + YARP Backend-for-Frontend under `bff/` that serves `angular-jig` and proxies an explicit allowlist of API routes (`Bff:ApiRoutes`, ADR-0003) on a single HTTPS origin:

1. **Hashed-key server-side session store (`ISessionStore`)**: Records are keyed by `SHA-256(sessionId)`, never by the raw cookie value, so a read-only store disclosure never yields live session cookies. Tokens (`access_token`, `refresh_token`) are encrypted at rest with ASP.NET Core Data Protection using a **per-session purpose string** (`Bff.SessionTokens.v1:{sessionKeyHash}`). The `id_token` is validated on callback and discarded rather than persisted or sent to the browser.
   - **Deliberate deviation from RFC 10017**: the RFC recommends server-side session storage for a BFF only at small scale. We keep it at every scale because it is what makes revocation immediate: logout, back-channel logout and an administrator deleting a session take effect on the next request, which a token held in a cookie cannot do before it expires. The cost is that more than one BFF instance needs shared stores (`ISessionStore`, `IAuthTransactionStore`, `ISessionRefreshLock`, `IJtiReplayCache`) and a shared Data Protection key ring, already tracked as follow-ups under Consequences.
2. **Zero tokens on logout**: `POST /bff/logout` never emits `id_token_hint` in the browser redirect URL; the end-session URL carries only `client_id`, `post_logout_redirect_uri`, and optional `logout_hint`.
3. **Confidential + PKCE back-channel exchange (RFC 10017 section 6.1)**: `BffHost` is a confidential client in every environment and authenticates every token-endpoint call (code exchange, refresh, revocation, client credentials) with `client_secret`. The BFF refuses to start without one, and outside Development it also refuses the committed placeholder secret and `RequireHttpsMetadata = false`. Client authentication is written in one method (`OidcClientService.AddClientAuthentication`), the single place `private_key_jwt` will plug in; it is tracked for production, not implemented. The BFF always enforces PKCE `S256` with a server-only `code_verifier`, asymmetric `alg` allowlist (`RS256`, `ES256`, `PS256`), and RFC 9207 `iss` validation.
4. **Single-flight per-session token refresh (`ISessionRefreshLock`)**: Concurrent `/api/*` requests serialize refresh per session with a double-check re-read so Refresh Token Rotation never triggers reuse detection. Single-node deployments use a keyed `SemaphoreSlim`; AKS multi-pod deployments plug in a distributed Redis lock with a TTL behind the same interface.
   - **A failed refresh ends the session only when the grant is gone (RFC 10017 section 6.1)**: only `invalid_grant` deletes the session. Timeouts, network errors, `429`, `5xx` and every other OAuth error keep it: the call proceeds with the current access token while it has not expired, and otherwise gets `503 {"error":"token_refresh_unavailable"}` with `Retry-After`, a code distinct from `401 session_expired` so the SPA does not treat an IdP outage as a sign-out. `invalid_client` is logged as an error because it means the BFF is misconfigured.
5. **Bidirectional YARP proxy hygiene**: Inbound, YARP strips `Cookie`, `Authorization`, `X-Bff-*`, `X-Guest-*`, and client-supplied `Forwarded`/`X-Forwarded-*` before attaching credentials. Outbound, YARP strips `Set-Cookie` from every downstream response so no downstream API can plant cookies on the BFF origin.
6. **Per-request CSP nonces & transport hardening**: `BffHost` stamps a fresh cryptographic CSP nonce per HTML request (`ngCspNonce` on `<app-root>`, `script-src 'self' 'nonce-...'` with `script-src-attr 'none'`, `style-src-elem 'self' 'nonce-...'`), emits `Strict-Transport-Security: max-age=31536000; includeSubDomains; preload`, and emits `Cache-Control: no-store` on `/bff/*`, `/api/*`, the trampoline, and nonced HTML responses.
   `style-src-attr 'unsafe-inline'` stays, and is the one inline allowance. `@ng-icons/lucide` ships every icon as SVG markup carrying `style="stroke-width:var(--ng-icon__stroke-width, 2)"`, and `ng-icon` writes that markup with `innerHTML`. Measured on 2026-12-23 by serving the production build through the BFF with `style-src-attr 'none'` and operating every route and overlay: 268 violations, every one from that string, which is identical across all 1,910 Lucide icons. Angular, SpartanNG and the CDK set styles through CSSOM, which CSP does not govern, and caused none. The allowance permits inline `style` attributes only: no script, no `<style>` elements (those stay nonced under `style-src-elem`), so an injected attribute can restyle an element but cannot add selectors that read the page.
7. **Capsule-local `.NET 10` SDK pin**: `bff/global.json` pins SDK `10.0.100` (`rollForward: latestFeature`).

## Consequences

### Positive

- XSS cannot exfiltrate `access_token`, `refresh_token`, `id_token`, or a replayable session secret.
- A read-only dump of `ISessionStore` yields neither raw session cookies (keys are SHA-256 hashes) nor plaintext tokens (encrypted with per-session Data Protection purposes).
- Downstream APIs cannot plant cookies on the BFF origin or trust spoofed forwarded/identity headers.
- Zero `'unsafe-inline'` for scripts, script attributes and `<style>` elements on the SPA.

### Negative

- Some IdPs display a logout confirmation prompt when `id_token_hint` is omitted; this is an accepted UX trade-off for strict zero-token-in-browser isolation.
- Multi-pod AKS deployments require shared Redis `ISessionStore` + `ISessionRefreshLock` and an external shared Data Protection key ring (Azure Blob Storage protected by Key Vault), tracked as a follow-up issue.
- `style-src-attr 'unsafe-inline'` remains while `@ng-icons/lucide` writes inline style attributes. Every icon uses the same string, so `style-src-attr 'unsafe-hashes' 'sha256-...'` for that one value would remove the allowance; not adopted yet.
- Per-audience downstream tokens via RFC 8693 Token Exchange are tracked as a follow-up issue; until implemented, downstream APIs must still validate `aud`.

## Rejected alternatives

- **Passing `id_token_hint` in RP-Initiated Logout URLs**: Leaks the user's `id_token` into browser history, referrer/telemetry surfaces, and JavaScript, contradicting the zero-token guarantee.
- **Keying `ISessionStore` by raw `sessionId`**: Turns any read-only store leak into immediate session hijacking.
- **Public OAuth SPA client in Angular**: Exposes bearer tokens directly to browser JS/XSS.
- **Storing tokens inside ASP.NET Core encrypted cookies**: Hits 4 KB limits, blocks server-side revocation, and breaks under Refresh Token Rotation concurrency.
