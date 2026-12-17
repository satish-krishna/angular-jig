# ADR-0002: 100% `SameSite=Strict` `__Host-` Cookies with Same-Origin Callback Trampoline

Status: Proposed
Date: 2026-12-17

## Context

In a BFF architecture, cookies are the sole browser-held credential. Two standard browser mechanics create tension when enforcing `SameSite=Strict` on every cookie:

1. **External deep links**: When a user clicks a link from Slack, email, or a bookmark to `https://app.example.com/missions/42`, browsers treat that top-level navigation as cross-site and omit `SameSite=Strict` cookies on the initial `GET`.
2. **OAuth 2.0 / OIDC callback redirects**: After interactive login, the external IdP redirects `302` back to `https://app.example.com/bff/callback?code=...&state=...`. Because the redirect originates from a cross-site IdP, browsers omit `SameSite=Strict` cookies on that `GET` request — including the OAuth transaction cookie (`__Host-bff_tx`) used to prevent Login CSRF.

Many BFF implementations resolve this by setting `SameSite=Lax` on the session cookie, the OAuth transaction cookie, or both. We explicitly require strict cookies everywhere with zero `SameSite=Lax` or `SameSite=None` cookies on the origin.

## Decision

Enforce `__Host-` + `HttpOnly; Secure; SameSite=Strict; Path=/` (and no `Domain` attribute) on **every** cookie issued by `BffHost`:

1. **`__Host-bff_session`**: `HttpOnly; Secure; SameSite=Strict; Path=/`. Carries the opaque 256-bit `sessionId`.
2. **`__Host-bff_tx`**: `HttpOnly; Secure; SameSite=Strict; Path=/; Max-Age=600`. Carries the opaque `txId` binding the initiating browser to the OAuth authorization transaction. Note that RFC 6265bis requires `Path=/` for any `__Host-` prefixed cookie (narrower paths cause browsers to reject the cookie).
3. **External deep links rely on the static SPA shell**: Because `BffHost` serves unauthenticated static `index.html` on `GET /missions/42`, the missing cookie on the initial cross-site navigation is harmless. Once Angular boots inside the BFF's own origin, its `provideAppInitializer` fires a **same-origin** `GET /bff/session` request — on which the browser automatically attaches `SameSite=Strict` `__Host-bff_session`.
4. **Same-origin callback trampoline for OAuth login**:
   - `GET /bff/login` is initiated by Angular as a same-origin navigation, so the browser sends any existing `SameSite=Strict` guest `__Host-bff_session` (allowing `BffHost` to capture `PreviousGuestSessionId` in `AuthTransaction` before redirecting to the IdP) and stores `SameSite=Strict` `__Host-bff_tx`.
   - `GET /bff/callback?code=...&state=...` arrives cross-site with no `Strict` cookies. It performs **no** cookie reads and **no** token exchange. Instead it responds `200 OK` with a minimal static HTML page (`Content-Security-Policy: default-src 'none'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'`, `Referrer-Policy: no-referrer`, `Cache-Control: no-store`) that loads `/bff/callback.js`.
   - `/bff/callback.js` executes inside the BFF's own origin, reads `code`, `state`, and `error` from `window.location.search`, and sends a same-origin `POST /bff/callback/complete` with `X-CSRF: 1`. Because the top-level document now belongs to the BFF origin, the browser attaches `SameSite=Strict` `__Host-bff_tx`.
   - `POST /bff/callback/complete` verifies `__Host-bff_tx` in constant time, atomically consumes `AuthTransaction`, exchanges `code + code_verifier` with the IdP, validates `id_token` + `nonce`, rotates `sessionId`, sets `SameSite=Strict` `__Host-bff_session`, clears `__Host-bff_tx`, and returns `{ "redirectTo": returnUrl }`.
   - `/bff/callback.js` finishes with `window.location.replace(redirectTo)`, scrubbing `?code=...&state=...` from browser history.

## Consequences

### Positive

- Zero `SameSite=Lax` or `SameSite=None` cookies exist anywhere on the origin, providing the strongest cookie-level CSRF posture browsers support.
- The `__Host-` prefix prevents sibling subdomains from reading or planting session or transaction cookies.
- External deep links into `angular-jig` remain seamlessly authenticated on load.
- Using an external `/bff/callback.js` requires zero `unsafe-inline` in CSP and keeps authorization codes out of browser history via `window.location.replace`.

### Negative

- Interactive login adds one extra local round trip (`GET /bff/callback` → `POST /bff/callback/complete`), typically a few milliseconds on the same origin.
- Browser-level Playwright tests (across two distinct origins such as `https://idp.localhost` and `https://app.localhost`) are required to verify the real browser `SameSite=Strict` stripping and trampoline attachment behavior beyond HTTP-client unit tests.
- Local development must run `BffHost` over HTTPS (using the ASP.NET Core dev certificate) because browsers reject `__Host-` + `Secure` cookies on plain HTTP (except `localhost` in some engines, which should not be relied on inconsistently).

## Rejected alternatives

- **`SameSite=Lax` on `__Host-bff_session`**: Common in server-rendered apps for external deep links, but unnecessary when serving a static-shell SPA that queries `/bff/session` from its own origin after boot.
- **`SameSite=Lax` on `__Host-bff_tx` only**: Simpler single-hop callback, but violates the requirement for strictly `SameSite=Strict` cookies everywhere and leaves the callback query string in browser history unless an extra redirect is added.
- **Dropping `__Host-bff_tx` and relying only on server-side `state`**: Vulnerable to Login CSRF, where an attacker forces a victim's browser to visit `/bff/callback?code=<attacker_code>&state=<attacker_state>` and log into the attacker's account.
- **Using `<meta http-equiv="refresh">` or server-side `302` from `/bff/callback`**: A `302` redirect chain from a cross-site initiator retains cross-site context so browsers still withhold `SameSite=Strict` cookies, and puts `code`/`state` in a second URL; a `200 OK` HTML page issuing a same-origin `POST` cleanly establishes same-origin context and moves `code`/`state` into the JSON body.
