# Concept: Single-Origin BFF for OAuth (PKCE) & Guest Sessions

## Overview

A single-origin **Backend-for-Frontend (BFF)** (ASP.NET Core `.NET 10` + YARP) serves the Angular SPA, terminates all OAuth 2.0 / OIDC flows on the server, and translates an opaque **`SameSite=Strict` `HttpOnly` session cookie** into downstream API credentials. The browser **never** sees an OAuth token (`access_token`, `refresh_token`, `id_token`) or PKCE secret (`code_verifier`).

Both **authenticated users** (interactive Authorization Code + PKCE) and **guest users** (supporting both **lazy** and **eager** session creation) share one server-side session model without ever weakening cookie security or exposing BFF JSON endpoints to cross-origin callers.

---

## High-Level Architecture

```mermaid
flowchart LR
    subgraph Browser["Browser (Angular SPA)"]
        SPA["Angular SPA - Zero tokens in JS or storage"]
        Jar["Cookie Jar - __Host-bff_session Strict HttpOnly"]
    end

    subgraph BFF["BFF Host (Single HTTPS Origin)"]
        Guard["UI Guard - Sec-Fetch, X-CSRF, Rate Limits"]
        Auth["Auth Endpoints - /bff/*"]
        Proxy["YARP Proxy - /api/*"]
        Store[("Session Store - Encrypted Tokens and Guest Data")]
    end

    IdP["OIDC Identity Provider (Interactive PKCE)"]
    API["Downstream APIs"]

    Browser <-->|"HTTPS same-origin + Strict Cookie + X-CSRF"| Guard
    Guard --> Auth
    Guard --> Proxy
    Auth <--> Store
    Auth <-->|"Back-channel /token, /revoke, JWKS"| IdP
    Browser -.->|"302 Interactive Login and Logout"| IdP
    Proxy <--> Store
    Proxy -->|"Bearer User JWT or Signed Guest JWT (Cookies stripped)"| API
```

---

## Interactive PKCE Login, Strict-Cookie Trampoline & Guest Upgrade

Because every cookie is `SameSite=Strict`, browsers withhold cookies on the cross-site `302` callback from the IdP. Rather than weakening any cookie to `SameSite=Lax`, `GET /bff/callback` serves a minimal static HTML trampoline whose same-origin script immediately completes the exchange via `POST /bff/callback/complete` (where the browser *does* attach the `SameSite=Strict` transaction cookie).

```mermaid
sequenceDiagram
    participant SPA as Browser (Angular SPA)
    participant BFF as BFF Host
    participant Store as Session & Tx Store
    participant IdP as OIDC IdP

    SPA->>BFF: Same-origin GET /bff/login?returnUrl=/app (carries Guest cookie if present)
    BFF->>Store: Save AuthTransaction (state -> txId, code_verifier, nonce, prevGuestId)
    BFF-->>SPA: 302 to IdP /authorize + Set-Cookie __Host-bff_tx (Strict, HttpOnly)

    SPA->>IdP: Interactive login (PKCE S256)
    IdP-->>SPA: 302 to /bff/callback?code=...&state=...
    SPA->>BFF: Cross-site GET /bff/callback (Strict cookies stripped by browser)
    BFF-->>SPA: 200 OK minimal HTML trampoline + /bff/callback.js (no-referrer, strict CSP)

    SPA->>BFF: Same-origin POST /bff/callback/complete + X-CSRF: 1 (attaches Strict __Host-bff_tx)
    BFF->>Store: Atomic consume AuthTransaction + verify txId == __Host-bff_tx
    BFF->>IdP: Back-channel POST /token (code + code_verifier)
    IdP-->>BFF: access_token, refresh_token, id_token
    BFF->>Store: Mint NEW sessionId, encrypt tokens, run Guest upgrade, delete old Guest
    BFF-->>SPA: 200 OK returnUrl + Set-Cookie __Host-bff_session (Strict) + clear __Host-bff_tx
    SPA->>SPA: window.location.replace(returnUrl) (scrubs code from history)
```

---

## Core Design Pillars

1. **Zero tokens in the browser**: Tokens are encrypted at rest in the backend session store (`IDataProtector`) and attached by YARP on `/api/*`. Concurrent SPA requests share a per-session **single-flight refresh lock** so Refresh Token Rotation never triggers reuse detection.
2. **100% `SameSite=Strict` `__Host-` cookies**: Every cookie uses `__Host-` + `HttpOnly; Secure; SameSite=Strict; Path=/`. External deep links still work because `index.html` is static and Angular's post-boot `GET /bff/session` call is same-origin; OAuth callbacks stay `Strict` via the trampoline above.
3. **Both Lazy and Eager Guest sessions (bot-safe)**: `GET /`, static assets, and `GET /bff/session` are strictly read-only and never allocate sessions. `GET /bff/session` advertises `guestPolicy` (`lazy` or `eager`). In `eager` mode, Angular's boot initializer calls `POST /bff/guest` (`X-CSRF: 1`); in `lazy` mode, a guest session is minted only on explicit user action or a guest write. Authenticated sessions calling `POST /bff/guest` receive `409 Conflict` (no silent downgrade). Downstream APIs receive a short-lived BFF-signed guest JWT (or cached `client_credentials` token + `X-Bff-Guest-Id`), never a user token.
4. **UI-only endpoint enforcement**: All XHR endpoints — including `GET /bff/session` and `GET /api/*` — require `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Mode: cors|same-origin`, `Sec-Fetch-Dest: empty`, and `X-CSRF: 1` (with CORS disabled). Only five protocol boundaries are exempted with compensating controls: static SPA routes, `GET /bff/login` (`same-origin` navigation), `GET /bff/callback` (stateless trampoline), `GET /bff/callback.js` (`same-origin` script), and `POST /bff/backchannel-logout` (signed IdP `logout_token` JWT).

---

## How This Protects Against Attack Vectors

| Attack Vector / Pattern | Protection Mechanism |
| --- | --- |
| **XSS Token / Credential Theft** | Tokens never reach browser JS or Web Storage; the session ID is `HttpOnly`. XSS cannot exfiltrate replayable tokens or offline credentials. |
| **Cross-Site Request Forgery (CSRF)** | Layered defense: `SameSite=Strict` cookies + mandatory `X-CSRF: 1` (even on `GET` XHRs) + `Sec-Fetch-Site: same-origin` + `Sec-Fetch-Dest: empty` + exact `Origin` check + CORS disabled. |
| **Login CSRF** | `POST /bff/callback/complete` verifies the `SameSite=Strict` `__Host-bff_tx` cookie against the server-side `AuthTransaction` in constant time; attackers cannot force victims into an attacker's IdP session. |
| **Auth Code Interception & Replay** | Mandatory PKCE (`S256`) with server-only `code_verifier`, single-use atomic consumption of `AuthTransaction`, `Referrer-Policy: no-referrer`, and `window.location.replace` scrubbing `?code&state` from browser history. |
| **Session Fixation (Guest → User)** | Upgrading a guest session always generates a brand-new 256-bit `sessionId` and immediately deletes the old guest record. |
| **Subdomain Cookie Tossing / Takeover** | `__Host-` prefix (`Secure`, `Path=/`, no `Domain`) prevents sibling subdomains from planting or reading cookies; `Sec-Fetch-Site: same-origin` rejects sibling-subdomain (`same-site`) requests. |
| **Open Redirect on Login** | `returnUrl` is strictly validated as a local relative path (rejecting external hosts, `//`, and `/\`). |
| **Clickjacking / UI Redressing** | `Content-Security-Policy: frame-ancestors 'none'` and `X-Frame-Options: DENY` block framing on all HTML responses. |
| **Direct URL-Bar / Cross-Site JSON Probing** | Requiring `X-CSRF: 1` and `Sec-Fetch-Dest: empty` on `GET /bff/session` and `GET /api/*` blocks direct browser navigation, `<img>`, `<script>`, and `<iframe>` inclusion. |
| **Refresh Token Reuse Revocation (Concurrency DoS)** | Per-session single-flight refresh lock with double-check re-read ensures parallel SPA calls trigger exactly one refresh request to the IdP. |
| **Session-Store Exhaustion (Crawlers / Bots)** | Zero session writes on `GET /`, static files, or `GET /bff/session`; `POST /bff/guest` and `GET /bff/login` enforce per-IP rate limits (with optional edge bot challenges in public deployments). |
| **Downstream Identity Spoofing & Cookie Leakage** | YARP strips all browser `Cookie`, `Authorization`, `X-Bff-*`, and `X-Guest-*` headers before attaching verified User Bearer or BFF-signed Guest JWTs. |
| **Zombie Sessions After IdP Logout / Compromise** | Server-side session store allows immediate deletion on logout, RFC 7009 refresh-token revocation, and OIDC back-channel logout (`POST /bff/backchannel-logout`) indexed by `(sub, sid)`. |
