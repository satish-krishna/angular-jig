# ADR-0002: 100% `SameSite=Strict` `__Host-Http-` Cookies with Per-Transaction Callback Trampoline

Status: Accepted (v2 hardened)
Date: 2026-12-17

## Context

In a BFF architecture, cookies are the sole browser-held credential. Enforcing `SameSite=Strict` on every cookie introduces three subtleties:

1. **External deep links**: Top-level cross-site `GET` navigations omit `SameSite=Strict` cookies.
2. **OAuth 2.0 / OIDC callback redirects**: The IdP's cross-site `302` redirect to `/bff/callback` omits `SameSite=Strict` cookies, including the transaction cookie that defeats Login CSRF.
3. **Concurrent multi-tab login and duplicate cookies**: A single fixed transaction cookie name (`__Host-Http-bff_tx`) causes two tabs logging in simultaneously to overwrite each other, and default cookie parsers silently pick one value if a request arrives with duplicate cookie names (for instance from subdomain cookie-jar manipulation).

## Decision

Enforce `__Host-Http-` + `HttpOnly; Secure; SameSite=Strict; Path=/` (and no `Domain` attribute) on **every** cookie issued by `BffHost`, with per-transaction names and strict duplicate rejection.

`__Host-Http-` (RFC 10017 section 6.1) keeps every `__Host-` guarantee and adds one: browsers refuse a cookie with this prefix when page script tries to set it through `document.cookie`, so an XSS payload cannot plant or overwrite the session or transaction cookie. Browsers that predate the prefix still treat the name as `__Host-`. `ValidateRuntimeOptions` refuses to start with a configured cookie name that lacks the prefix. Changed from `__Host-` on 2026-12-23; sessions issued under the old names are not read, so everyone signs in again once.

The cookies:

1. **Session cookie (`__Host-Http-bff_session`)**: `HttpOnly; Secure; SameSite=Strict; Path=/`. Carries the opaque 256-bit `sessionId`.
2. **Per-transaction OAuth cookie (`__Host-Http-bff_tx_{txKey}`)**: `HttpOnly; Secure; SameSite=Strict; Path=/; Max-Age=600`. Each `GET /bff/login` generates a short non-secret `txKey` stored inside `AuthTransaction` (keyed by `state`) so parallel logins in multiple tabs never overwrite each other.
3. **Exact-name cookie parsing with duplicate rejection**: `BffCookieService` inspects raw `Cookie` request headers directly and rejects any request carrying duplicate `__Host-Http-bff_session` or `__Host-Http-bff_tx_*` entries (`400 Bad Request`).
4. **External deep links rely on the static SPA shell**: Cross-site `GET /missions/42` loads static `index.html` without needing a cookie; once Angular boots on the BFF origin, its same-origin `GET /bff/session` call carries `SameSite=Strict` `__Host-Http-bff_session`.
5. **Same-origin callback trampoline (`GET /bff/callback` → `/bff/callback.js` → `POST /bff/callback/complete`)**:
   - `GET /bff/login` is a same-origin navigation that captures `PreviousSessionId` (and `PreviousGuestId` if guest), creates `AuthTransaction` (10-minute TTL, global cap enforced), sets `__Host-Http-bff_tx_{txKey}`, and redirects to the IdP.
   - `GET /bff/callback?code=...&state=...` arrives cross-site with no `Strict` cookies. It reads no cookies, writes nothing from the query string into the DOM (including `error` / `error_description`), and returns a static HTML page with `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, and `Content-Security-Policy: default-src 'none'; script-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'` loading `/bff/callback.js`. Query strings on `/bff/callback` are scrubbed from access and telemetry logs.
   - `/bff/callback.js` runs in the BFF origin and sends `POST /bff/callback/complete` (`X-CSRF: 1`, `{ code, state, iss, error, errorDescription }`), attaching `__Host-Http-bff_tx_{txKey}` (`SameSite=Strict`).
   - `POST /bff/callback/complete` atomically consumes `AuthTransaction` (any attempt with a given `state` consumes it), verifies `__Host-Http-bff_tx_{txKey}` in constant time, exchanges `code + code_verifier` with client authentication, validates `id_token` (asymmetric `alg` allowlist, `iss`, `aud`, `exp`, `nonce`) and RFC 9207 `iss`, rotates `sessionId` (deleting any previous guest or authenticated session), sets `__Host-Http-bff_session`, clears `__Host-Http-bff_tx_{txKey}`, and returns the stored `returnUrl`.
   - `/bff/callback.js` resolves `new URL(returnUrl, location.origin)` and calls `window.location.replace(...)` only when the resolved origin matches `location.origin`, scrubbing `?code&state` from browser history.

## Consequences

### Positive

- Zero `SameSite=Lax` or `SameSite=None` cookies exist anywhere on the origin.
- Multi-tab concurrent logins succeed independently without clobbering transaction cookies.
- Duplicate cookie-name injection is rejected deterministically before session lookup.
- Authorization codes never appear in browser history, `Referer` headers, DOM output, or access logs.

### Negative

- Adds one local same-origin round trip (`GET /bff/callback` → `POST /bff/callback/complete`) on login.
- Sibling subdomains can still evict cookies by overflowing the browser's cookie jar (which causes logout, never privilege escalation).

## Rejected alternatives

- **Single shared `__Host-Http-bff_tx` cookie**: Breaks when a user opens two login tabs simultaneously.
- **Weakening `__Host-Http-bff_tx` or `__Host-Http-bff_session` to `SameSite=Lax`**: Unnecessary when serving a static SPA shell with a same-origin callback trampoline.
- **Rendering `error` / `error_description` from `/bff/callback` into HTML**: Introduces DOM/reflected XSS risk on an unauthenticated callback page.
