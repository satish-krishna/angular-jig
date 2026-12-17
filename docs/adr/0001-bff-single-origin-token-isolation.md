# ADR-0001: Single-Origin `.NET 10` BFF with Backend-Only Token Isolation

Status: Proposed (v2 hardened)
Date: 2026-12-17

## Context

`angular-jig` is a browser-based Angular 22 SPA that needs to authenticate human users through interactive OAuth 2.0 / OIDC Authorization Code Flow with PKCE (`S256`) and call downstream APIs without exposing OAuth tokens (`access_token`, `refresh_token`, `id_token`) or PKCE secrets (`code_verifier`) to browser JavaScript — including during logout.

Running an OAuth public client inside the browser puts bearer tokens in JavaScript memory or Web Storage where any XSS vulnerability yields replayable credentials usable from an attacker's infrastructure. Relying on silent iframe renewal breaks under third-party cookie restrictions. Conversely, storing encrypted tokens directly inside an authentication cookie hits 4 KB browser limits, prevents back-channel revocation, and cannot coordinate Refresh Token Rotation across concurrent SPA requests.

**Scope of the guarantee**: Backend-only token isolation removes token theft and CSRF as attack classes, but does not remove XSS session riding while a tab is open. XSS is contained separately by SPA hardening (per-request CSP nonces eliminating `'unsafe-inline'`, plus Trusted Types evaluation tracked as follow-up).

## Decision

Introduce an ASP.NET Core (`.NET 10` / `net10.0`) + YARP Backend-for-Frontend under `bff/` that serves `angular-jig` and proxies `/api/*` on a single HTTPS origin:

1. **Hashed-key server-side session store (`ISessionStore`)**: Records are keyed by `SHA-256(sessionId)`, never by the raw cookie value, so a read-only store disclosure never yields live session cookies. Tokens (`access_token`, `refresh_token`) are encrypted at rest with ASP.NET Core Data Protection using a **per-session purpose string** (`Bff.SessionTokens.v1:{sessionKeyHash}`). The `id_token` is validated on callback and discarded rather than persisted or sent to the browser.
2. **Zero tokens on logout**: `POST /bff/logout` never emits `id_token_hint` in the browser redirect URL; the end-session URL carries only `client_id`, `post_logout_redirect_uri`, and optional `logout_hint`.
3. **Confidential + PKCE back-channel exchange**: `BffHost` authenticates at the token endpoint (`client_secret` in dev/test; `private_key_jwt` tracked for AKS production) and always enforces PKCE `S256` with a server-only `code_verifier`, asymmetric `alg` allowlist (`RS256`, `ES256`, `PS256`), and RFC 9207 `iss` validation.
4. **Single-flight per-session token refresh (`ISessionRefreshLock`)**: Concurrent `/api/*` requests serialize refresh per session with a double-check re-read so Refresh Token Rotation never triggers reuse detection. Single-node deployments use a keyed `SemaphoreSlim`; AKS multi-pod deployments plug in a distributed Redis lock with a TTL behind the same interface.
5. **Bidirectional YARP proxy hygiene**: Inbound, YARP strips `Cookie`, `Authorization`, `X-Bff-*`, `X-Guest-*`, and client-supplied `Forwarded`/`X-Forwarded-*` before attaching credentials. Outbound, YARP strips `Set-Cookie` from every downstream response so no downstream API can plant cookies on the BFF origin.
6. **Per-request CSP nonces & transport hardening**: `BffHost` stamps a fresh cryptographic CSP nonce per HTML request (`ngCspNonce` on `<app-root>`, `style-src 'self' 'nonce-...'`, `script-src 'self' 'nonce-...'`, zero `'unsafe-inline'`), emits `Strict-Transport-Security: max-age=31536000; includeSubDomains; preload`, and emits `Cache-Control: no-store` on `/bff/*`, `/api/*`, the trampoline, and nonced HTML responses.
7. **Capsule-local `.NET 10` SDK pin**: `bff/global.json` pins SDK `10.0.100` (`rollForward: latestFeature`).

## Consequences

### Positive

- XSS cannot exfiltrate `access_token`, `refresh_token`, `id_token`, or a replayable session secret.
- A read-only dump of `ISessionStore` yields neither raw session cookies (keys are SHA-256 hashes) nor plaintext tokens (encrypted with per-session Data Protection purposes).
- Downstream APIs cannot plant cookies on the BFF origin or trust spoofed forwarded/identity headers.
- Zero `'unsafe-inline'` in `script-src` or `style-src` on the SPA.

### Negative

- Some IdPs display a logout confirmation prompt when `id_token_hint` is omitted; this is an accepted UX trade-off for strict zero-token-in-browser isolation.
- Multi-pod AKS deployments require shared Redis `ISessionStore` + `ISessionRefreshLock` and an external shared Data Protection key ring (Azure Blob Storage protected by Key Vault), tracked as a follow-up issue.
- Per-audience downstream tokens via RFC 8693 Token Exchange are tracked as a follow-up issue; until implemented, downstream APIs must still validate `aud`.

## Rejected alternatives

- **Passing `id_token_hint` in RP-Initiated Logout URLs**: Leaks the user's `id_token` into browser history, referrer/telemetry surfaces, and JavaScript, contradicting the zero-token guarantee.
- **Keying `ISessionStore` by raw `sessionId`**: Turns any read-only store leak into immediate session hijacking.
- **Public OAuth SPA client in Angular**: Exposes bearer tokens directly to browser JS/XSS.
- **Storing tokens inside ASP.NET Core encrypted cookies**: Hits 4 KB limits, blocks server-side revocation, and breaks under Refresh Token Rotation concurrency.
