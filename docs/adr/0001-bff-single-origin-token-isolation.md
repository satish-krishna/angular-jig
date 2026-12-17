# ADR-0001: Single-Origin `.NET 10` BFF with Backend-Only Token Isolation

Status: Proposed
Date: 2026-12-17

## Context

`angular-jig` is a browser-based Angular 22 SPA that needs to authenticate human users through interactive OAuth 2.0 / OIDC Authorization Code Flow with PKCE (`S256`) and call downstream APIs without exposing OAuth tokens (`access_token`, `refresh_token`, `id_token`) or PKCE secrets (`code_verifier`) to browser JavaScript.

Running an OAuth public client inside the browser puts bearer tokens in JavaScript memory or Web Storage where any XSS vulnerability immediately yields replayable credentials usable from an attacker's infrastructure. Relying on silent iframe token renewal also breaks under modern third-party cookie restrictions. Conversely, storing encrypted OAuth tokens directly inside an ASP.NET Core authentication cookie runs into browser 4 KB cookie size limits once IdP claims plus access, refresh, and ID tokens are included, prevents server-side revocation on OIDC back-channel logout, and cannot coordinate Refresh Token Rotation across concurrent SPA requests.

## Decision

Introduce an ASP.NET Core (`.NET 10` / `net10.0`) + YARP Backend-for-Frontend under `bff/` that serves the `angular-jig` SPA and proxies `/api/*` on a single HTTPS origin:

1. **Server-side session store (`ISessionStore`)**: All OAuth tokens (`access_token`, `refresh_token`, `id_token`) are stored strictly on the server and encrypted at rest using ASP.NET Core Data Protection (`IDataProtector`, purpose `"Bff.SessionTokens.v1"`). Only an opaque 256-bit `sessionId` crosses to the browser in an `HttpOnly` cookie, and only non-sensitive metadata (`publicSessionId`, `kind`, `user`, `guestPolicy`) is returned by `GET /bff/session`.
2. **Confidential + PKCE back-channel exchange**: `BffHost` generates `code_verifier` server-side and never sends it to the browser. Even when configured with a `client_secret`, PKCE (`S256`) is always enforced (RFC 9700).
3. **Single-flight per-session token refresh (`ISessionRefreshLock`)**: Because Angular views fire parallel `/api/*` calls on navigation, refreshes are serialized per `sessionId` with a double-check re-read after lock acquisition so Refresh Token Rotation never triggers reuse detection. Single-node deployments use a keyed `SemaphoreSlim`; multi-pod deployments swap in a Redis-backed lock behind the same interface.
4. **YARP reverse proxy boundary**: YARP strips incoming `Cookie`, `Authorization`, `X-Bff-*`, and `X-Guest-*` headers before forwarding `/api/*`, then attaches the backend-managed `Authorization: Bearer <access_token>` (or guest credential). Downstream APIs never see browser cookies, and the browser never sees OAuth tokens.
5. **Single-origin SPA hosting**: In production, `BffHost` serves `dist/angular-jig/browser` directly; in local development, `BffHost` sits in front on HTTPS and proxies SPA routes and HMR WebSockets to `ng serve`.
6. **Capsule-local `.NET 10` SDK pin**: `bff/global.json` pins SDK `10.0.100` (`rollForward: latestFeature`) so the BFF builds consistently regardless of parent directory `global.json` files.

## Consequences

### Positive

- XSS inside the SPA can no longer exfiltrate `access_token`, `refresh_token`, or a replayable session secret.
- Back-channel OIDC logout (`POST /bff/backchannel-logout`) can immediately invalidate server-side sessions indexed by `(sub, sid)`.
- Token refresh rotation is safe under concurrent SPA API calls.
- Development and production share identical same-origin HTTPS cookie and OAuth redirect behavior.

### Negative

- The BFF is stateful (requiring a shared `ISessionStore` and distributed `ISessionRefreshLock`, such as Redis, when scaled horizontally across multiple pods).
- All `/api/*` traffic transits the BFF process, making the BFF a latency-sensitive hop that must stay lightweight and non-blocking.
- Contributors running the full authenticated stack locally need the `.NET 10` SDK (plus Docker for Keycloak if testing interactive login against a real IdP).

## Rejected alternatives

- **Public OAuth SPA client in Angular (`angular-oauth2-oidc`)**: Exposes tokens to browser JS/XSS and breaks silent refresh under third-party cookie blocking.
- **ASP.NET Core encrypted cookie holding tokens**: Exceeds 4 KB cookie limits with real IdP claims/tokens, cannot support server-side revocation, and cannot serialize refresh token rotation across parallel requests.
- **Returning a JS-readable session ID in JSON/headers**: Recreates the exact credential-exfiltration blast radius of storing bearer tokens in JS.
- **Adopting Duende BFF commercial package**: Solid production choice when buying commodity plumbing, but rejected here so the unified Guest + OAuth PKCE model, strict cookie trampoline, and UI-only enforcement stay self-contained, inspectable, and free of licensing constraints inside `angular-jig`.
