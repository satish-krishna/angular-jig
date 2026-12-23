# ADR-0003: UI-Only BFF Endpoint Enforcement (`Sec-Fetch-*`, `X-CSRF`, Path Normalization) and Guard Matrix

Status: Proposed (v2 hardened)
Date: 2026-12-17

## Context

The BFF exists solely to serve `angular-jig` — not third-party websites, sibling subdomains, iframes, or direct URL-bar hits on JSON endpoints. Additionally, any mismatch between how the security guard and YARP interpret encoded paths (`%2F`, `%5C`, `..`, `//`) can bypass route-level rules, and non-XHR transports (SignalR WebSockets, streaming, downloads) require explicit matrix rows rather than ad hoc exemptions.

## Decision

Enforce a unified pre-routing path-normalization guard, browser Fetch Metadata + `X-CSRF` + `Origin` rules, disabled CORS, anti-framing headers, and rate limiting across every route in an explicit **Endpoint Guard Matrix**:

### 1. Pre-routing path normalization

Before routing, reject any request targeting `/bff/*` or `/api/*` whose raw target contains encoded slashes (`%2F`), raw or encoded backslashes (`\`, `%5C`), dot segments (`..`), or double slashes (`//`) with `400 Bad Request`. The guard middleware and YARP always evaluate the exact same normalized path.

### 2. Endpoint Guard Matrix

| Route | Request type | Required checks |
| --- | --- | --- |
| `GET /bff/session`, `POST /bff/guest`, `POST /bff/logout`, `POST /bff/callback/complete`, listed `Bff:ApiRoutes`, `/hubs/*/negotiate` | XHR / fetch | `Sec-Fetch-Site: same-origin`; `Sec-Fetch-Mode: cors` or `same-origin`; `Sec-Fetch-Dest: empty`; `X-CSRF: 1` (including on `GET`); exact `Origin` on unsafe methods, and matching `Origin` whenever `Origin` is present on `GET`. Missing Fetch Metadata fails closed (`403`). |
| Static SPA routes | Navigation | No cookies read, no session writes; per-request CSP nonce (`script-src` and `style-src-elem` nonced, no `'unsafe-inline'` except `style-src-attr`, see ADR-0001 decision 6) and `Cache-Control: no-store` on `index.html`. |
| `GET /bff/login` | Same-origin navigation | `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Mode: navigate`, `Sec-Fetch-Dest: document`; IPv4 / IPv6 `/64` rate limit; pending transaction cap; strict `returnUrl` validation (reject `//`, `/\`, `%5C`, raw/encoded control characters). |
| `GET /bff/callback` | Cross-site navigation | Stateless static HTML trampoline, `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, strict CSP (`default-src 'none'; script-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`), query-string log scrubbing. |
| `GET /bff/callback.js` | Script | `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Dest: script`. |
| `POST /bff/backchannel-logout` | Server to server | Signed `logout_token` JWT (cached JWKS, asymmetric `alg` allowlist, `iss`, `aud`, `iat`, `exp`, `events`, no `nonce`, `sub` or `sid`, `jti` replay cache, throttled unknown-`kid` JWKS refresh), rate limit, body size cap (`16 KB`), optional IP allowlist. |
| `/hubs/*` WebSocket upgrade *(follow-up)* | WebSocket | Mandatory exact `Origin`; `Sec-Fetch-Site: same-origin`; `Sec-Fetch-Mode: websocket`; valid session cookie. SignalR restricted to WebSockets transport (no `EventSource` exemption). |
| File downloads / images under `/api/*` *(follow-up)* | XHR / fetch | Fetched as a `Blob` under the XHR guard. Where navigation is unavoidable, a guarded `POST /bff/download-ticket` issues a single-use, session-bound URL with a 30-second TTL. |

Server-sent streams use `fetch` with a readable stream rather than `EventSource` so they remain inside the XHR guard.

### 2a. Explicit API route allowlist (RFC 10017 section 6.1)

The BFF forwards only the API endpoints listed in `Bff:ApiRoutes`, each an exact path (route parameters such as `{id}` allowed) with its HTTP methods and policy. It refuses to start on an empty list, a duplicate `RouteId`, a path without a leading `/`, a catch-all (`{*...}` or `{**...}`), or a missing or unsupported method. Any other request under `/api/`, including a listed path with an unlisted method, gets `404 {"error":"route_not_listed"}` before the SPA development proxy and before the SPA fallback could answer it, and logs a warning naming the method and path (control characters replaced, length capped) and the setting to change. The refusal still runs the XHR guard, closing an earlier gap where an unmatched `/api/` request reached the SPA fallback without it.

### 3. Honest boundary for non-browser clients and XSS

- **Non-browser clients (`curl`, bots, headless browsers)**: HTTP headers can be forged outside a browser sandbox. Authenticated endpoints rely on `HttpOnly` cookies minted only through interactive PKCE; unauthenticated endpoints (`POST /bff/guest`, `GET /bff/login`) rely on IPv4 / IPv6 `/64` rate limits (reading client IP from `ForwardedHeaders` configured with known proxies only), global store caps, short untouched-guest TTLs, and optional edge bot challenges in public deployments.
- **Same-origin XSS**: `Sec-Fetch-*` and `X-CSRF: 1` do not stop same-origin script from riding an active session. XSS risk is reduced by SPA CSP nonces (implemented now), Trusted Types + SRI (follow-up), and short idle timeouts.

## Consequences

### Positive

- Path-confusion bypasses between the security guard and YARP are eliminated before routing.
- Every BFF endpoint is mechanically checked in CI (`bff/scripts/check-bff-security.mjs`) to guarantee it declares `.RequireUiXhr()` or `.AllowProtocolException(...)`.
- SignalR, streaming, and downloads have clear security contracts before any feature introduces them.

### Negative

- Every new route class must be added explicitly to the Endpoint Guard Matrix and `UiAccessPolicy` enum before shipping.
- Developers debugging `/bff/session` or `/api/*` directly must send `X-CSRF: 1` and Fetch Metadata headers (or use browser DevTools `fetch()`).

## Rejected alternatives

- **Validating `Origin` only on unsafe methods**: Leaves unexpected `Origin` headers on `GET` XHR calls unchecked.
- **Exempting `EventSource` for SignalR / SSE**: Weakens the XHR guard unnecessarily when WebSockets and `fetch` readable streams preserve full same-origin controls.
- **Embedding a static UI API key in Angular**: Trivially extracted from the JS bundle and provides zero defense against `curl`.
