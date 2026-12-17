# ADR-0003: UI-Only BFF Endpoint Enforcement (`Sec-Fetch-*` + `X-CSRF`) and Exceptions

Status: Proposed
Date: 2026-12-17

## Context

The BFF exists solely to serve the `angular-jig` UI — it is not a general-purpose public API for third-party websites, cross-origin scripts, iframes, or direct browser address-bar browsing of JSON endpoints. We want to ensure BFF endpoints can only be invoked by the UI, while being explicit about:

1. What web browsers can strictly enforce vs. what non-browser clients (`curl`, bots, scripts) can forge on the open internet.
2. Which specific BFF endpoints cannot require XHR-only headers because of how HTTP navigation and OIDC protocol redirects work.

## Decision

Layer browser-enforced origin and Fetch Metadata checks with custom-header CSRF protection, disabled CORS, anti-framing headers, and rate limiting — and explicitly enumerate the five endpoints that require protocol exceptions:

### 1. Default policy for all UI XHR endpoints

Every XHR endpoint (`GET /bff/session`, `POST /bff/guest`, `POST /bff/callback/complete`, `POST /bff/logout`, and `ANY /api/**`) must satisfy **all** of the following:

- **Custom header required on reads and writes**: `X-CSRF: 1` is required on **all** HTTP methods including `GET`. Because custom headers cannot be attached by browser address-bar navigation, `<form>`, `<img>`, `<script>`, or simple cross-origin requests without a CORS preflight (and CORS is completely disabled), this blocks both CSRF and casual direct URL-bar hits on JSON endpoints.
- **Fetch Metadata headers (`Sec-Fetch-*`)**: Browsers treat `Sec-*` as forbidden header names that JavaScript cannot forge. Require:
  - `Sec-Fetch-Site: same-origin` (rejects `cross-site`, sibling-subdomain `same-site`, and address-bar `none`).
  - `Sec-Fetch-Mode: cors` or `same-origin` (rejects `navigate` and `no-cors`).
  - `Sec-Fetch-Dest: empty` (permits `fetch`/`XMLHttpRequest` only; rejects `document`, `iframe`, `image`, `script`).
  - Configurable missing-header policy: `FailClosed` by default (rejects missing `Sec-Fetch-*` with `403 Forbidden`), with an optional `FallbackToOriginAndCsrf` setting only if an upstream corporate proxy strips Fetch Metadata headers.
- **Exact `Origin` check on mutations**: All `POST`, `PUT`, `PATCH`, and `DELETE` requests must carry an `Origin` header matching the BFF's exact scheme, host, and port.
- **No CORS & no framing**: Never emit `Access-Control-Allow-Origin`. Emit `Content-Security-Policy: frame-ancestors 'none'` and `X-Frame-Options: DENY` on all HTML responses.

### 2. Five mandatory protocol exceptions

Five endpoint categories cannot enforce the full XHR policy because they are invoked by browser navigation, script tags, or the external IdP:

| Exception | Endpoint(s) | Why the full XHR policy cannot apply | Enforced compensating controls |
| --- | --- | --- | --- |
| **1. SPA entry & static assets** | `GET /`, `/*.js`, `/*.css`, SPA routes | Users open the app from bookmarks, address bar (`none`), or external links (`cross-site` `navigate`). | Public static assets only; zero session writes and zero secrets. |
| **2. Interactive login start** | `GET /bff/login` | Top-level `window.location.assign` navigation cannot send `X-CSRF: 1` and arrives with `Sec-Fetch-Mode: navigate` / `Sec-Fetch-Dest: document`. | Require `Sec-Fetch-Site: same-origin` (blocks external sites from bouncing users into login), strict local `returnUrl` validation, and per-IP rate limiting. |
| **3. OIDC callback arrival** | `GET /bff/callback` | Arrives via a cross-site `302` redirect from the external IdP (`Sec-Fetch-Site: cross-site`, `navigate`, `document`). | Performs **no** cookie reads and **no** token exchange; serves only the static HTML trampoline under strict CSP (`default-src 'none'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'`) and `Referrer-Policy: no-referrer`. |
| **4. Callback trampoline script** | `GET /bff/callback.js` | Loaded via `<script src="/bff/callback.js">`, which cannot attach `X-CSRF: 1`. | Require `Sec-Fetch-Site: same-origin` and `Sec-Fetch-Dest: script`; static public file with zero secrets. |
| **5. OIDC back-channel logout** | `POST /bff/backchannel-logout` | Server-to-server call from the IdP backend with no browser cookies or `Sec-Fetch-*` headers. | Cryptographic validation of the signed OIDC `logout_token` JWT against IdP JWKS (`iss`, `aud`, `events`, `sid`/`sub`, no `nonce`), plus optional IP/network allowlist. |

### 3. Honest boundary for non-browser clients (`curl`, Postman, bots)

No server on the public internet can cryptographically prove an HTTP request originated from Angular JavaScript rather than `curl`, because `curl` runs outside the browser sandbox and can forge `Origin`, `X-CSRF: 1`, and `Sec-Fetch-*`. The real defenses against non-browser callers are:

- **Authenticated endpoints**: Protected by the `HttpOnly` `__Host-bff_session` cookie issued only after interactive PKCE login. A non-browser client cannot obtain one unless a real user logs in and copies their own cookie from DevTools (and even then is bounded by that user's scopes and rate limits).
- **Guest & unauthenticated endpoints (`POST /bff/guest`, `GET /bff/login`)**: Protected by ASP.NET Core `RateLimiterMiddleware` (per-IP sliding-window quotas) and short sliding TTLs, with an explicit extension point for edge WAF / bot challenges (such as Turnstile or Private Access Tokens) in internet-facing deployments.

### 4. Future binary downloads or `<img>` endpoints under `/api/**`

If a future `angular-jig` feature renders protected images or file downloads from `/api/**`, the default pattern is to fetch them through `HttpClient` (which carries `X-CSRF: 1` and `Sec-Fetch-Dest: empty`) and bind an object `Blob` URL rather than weakening `/api/**` globally. If streaming large files via `<a download>` is ever needed, that specific YARP route must explicitly opt into `AllowBrowserNavigation` while still enforcing `Sec-Fetch-Site: same-origin` and `SameSite=Strict` cookies.

## Consequences

### Positive

- Cross-origin websites, sibling subdomains, iframes, and direct address-bar hits are uniformly blocked at the middleware layer before reaching `/bff/*` handlers or YARP.
- Requiring `X-CSRF: 1` on `GET /bff/session` and `GET /api/**` eliminates JSON-in-address-bar exposure and cross-site resource inclusion in one rule.
- Every exception is explicit, minimal, and backed by compensating controls (especially `/bff/callback`, which does zero auth work until same-origin `POST /bff/callback/complete`).

### Negative

- Developers cannot open `/bff/session` or `/api/*` directly in a browser tab during debugging without using DevTools `fetch()` or an HTTP client passing the required headers.
- Integration tests must explicitly supply `X-CSRF: 1` and `Sec-Fetch-*` headers (which is also a benefit: tests continuously verify the middleware cannot be bypassed).
- If deployed behind a corporate proxy that strips `Sec-Fetch-*`, operators must intentionally enable `FallbackToOriginAndCsrf`.

## Rejected alternatives

- **Embedding a static "UI API key" in the Angular bundle**: Security theater — anything shipped in browser JavaScript is trivially extracted from DevTools or the bundle and adds zero protection against `curl`.
- **Checking `Referer` alone**: Unreliable under strict `Referrer-Policy` headers (such as `no-referrer`) and easily omitted; `Sec-Fetch-Site` + `Origin` + `X-CSRF: 1` is modern, deterministic, and independent of referrer stripping.
- **Requiring `X-CSRF: 1` only on `POST`/`PUT`/`PATCH`/`DELETE`**: Leaves `GET /bff/session` and `GET /api/*` open to direct URL-bar navigation and cross-site inclusion vectors; extending `X-CSRF: 1` + `Sec-Fetch-Dest: empty` to `GET` XHR endpoints closes that gap at near-zero cost in Angular's `bffHttpInterceptor`.
- **Double-submit antiforgery cookie (`XSRF-TOKEN`) instead of `X-CSRF: 1`**: Adds cookie-sync races across tabs and after session rotation without adding strength over `SameSite=Strict` + `Sec-Fetch-Site: same-origin` + `X-CSRF: 1` + disabled CORS.
