# StrictBff.AspNetCore

Drop-in `.NET 10` ASP.NET Core + YARP Backend-for-Frontend (BFF) library for single-origin SPAs.

## Features

- **Zero tokens in the browser** (including logout — no `id_token_hint`), hashed session keys (`SHA-256`), and per-session Data Protection token encryption.
- **100% `SameSite=Strict` `__Host-Http-` cookies** (`__Host-Http-bff_session` and per-transaction `__Host-Http-bff_tx_{txKey}`) with a same-origin OAuth PKCE callback trampoline and duplicate-cookie rejection.
- **Dual Lazy & Eager Guest sessions** with bounded allocation (IPv4/IPv6 `/64` rate limits, live guest and pending transaction caps, 30-minute untouched-guest idle TTL, and the BFF's own client-credentials token downstream: guests belong to the BFF, ADR-0004).
- **Forwarded headers from named proxies only**: `X-Forwarded-For` and `X-Forwarded-Proto` are read only from an address listed in `Bff:KnownProxies` or inside a CIDR in `Bff:KnownNetworks` (for an ingress whose addresses change), up to `Bff:ForwardLimit` hops (default 1; a CDN in front of an ingress is 2). With both lists empty they are ignored, so a client cannot choose its own address to escape the per-client limits. Behind a TLS-terminating proxy, list the proxy or its network.
- **UI-only endpoint guard** (`Sec-Fetch-*`, `X-CSRF: 1` on reads and writes, `Origin` validation, pre-routing path normalization, bidirectional YARP header/cookie hygiene).
- **Per-request CSP nonces** stamped onto SPA `index.html` (`ngCspNonce` + `<script>`/`<style>` nonces) in both static production hosting and `SpaDevServerUrl` dev proxying, with `Cache-Control: no-store` and HSTS. No `'unsafe-inline'` for scripts or `<style>` elements; `style-src-attr 'unsafe-inline'` remains because `@ng-icons/lucide` icon markup carries a `style` attribute (ADR-0001 decision 6).
- **Confidential client, always** (RFC 10017 section 6.1): startup fails without `Bff:Oidc:ClientSecret`, and outside Development also on the placeholder secret or `RequireHttpsMetadata = false`.
- **Explicit API route allowlist**: only `Bff:ApiRoutes` entries (exact path, methods, policy) are proxied; catch-alls are refused at startup and unlisted requests get `404 route_not_listed` with a warning log.
- **Refresh failures keep the session**: only `invalid_grant` signs the user out; an unreachable IdP means the current token while valid, then `503 token_refresh_unavailable`.
- **Server-side sessions at every scale**, for immediate revocation: a deliberate deviation from RFC 10017's small-scale recommendation. More than one instance needs the shared stores below.

## Quick start

```csharp
using StrictBff.AspNetCore;
using StrictBff.AspNetCore.Configuration;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddStrictBff(builder.Configuration.GetSection(BffOptions.SectionName));
    // Optional overrides for multi-pod / custom apps:
    // .AddSessionStore<RedisSessionStore>()
    // .AddAuthTransactionStore<RedisAuthTransactionStore>()
    // .AddRefreshLock<RedisSessionRefreshLock>()
    // .AddJtiReplayCache<RedisJtiReplayCache>()
    // .AddGuestUpgradeHandler<MyGuestUpgradeHandler>();

var app = builder.Build();

app.UseStrictBff();
app.MapStrictBff();

app.Run();
```

## API routes

Every downstream endpoint the SPA may call is listed. Nothing else under `/api/` is forwarded.

```json
"ApiRoutes": [
  { "RouteId": "api-ops-assets", "Path": "/api/ops/assets", "Methods": ["GET"], "Policy": "GuestOrAuthenticated" },
  { "RouteId": "api-widgets-item", "Path": "/api/widgets/{id}", "Methods": ["GET", "PUT", "DELETE"], "Policy": "AuthenticatedOnly" }
]
```

Policies: `AllowAnonymous`, `GuestOrAuthenticated`, `GuestAutoCreate` (creates a lazy guest on a write), `AuthenticatedOnly`. Methods: `GET`, `HEAD`, `POST`, `PUT`, `PATCH`, `DELETE`. Signed-in calls carry the user's access token; guest calls carry the BFF's client-credentials token (ADR-0004).

| Response | Meaning |
| --- | --- |
| `404 route_not_listed` | Path or method not in `ApiRoutes`; the log names what to add. |
| `401 authentication_required` / `401 session_expired` | No session for the policy, or the refresh grant is gone. |
| `503 token_refresh_unavailable` | The IdP could not refresh and the current token has expired; the session is kept. |
| `503 app_token_unavailable` | The IdP would not issue the BFF's guest token; the guest session is kept. |

## Session key/value scoping (`WriteOnce` vs `Mutable`)

Each active session (guest or authenticated) supports bounded server-side key/value storage across **two isolated namespaces**:

- **Server-only namespace** (`ISessionDataService.*ServerItem*`): Strictly backend-only, never readable or writable over HTTP.
- **Client namespace** (`/bff/session/items/{key}`): Strictly governed by BFF server configuration (`Bff:SessionData:ClientAllowedKeys` mapping allowed keys to `WriteOnce` or `Mutable`). The browser never selects write mode and cannot touch unlisted or server-only keys.

- **`SessionItemWriteMode.WriteOnce`**: Set once and read multiple times (subsequent overwrites or deletes return `409 Conflict`). Ideal for pinning a session to a single named transaction.
- **`SessionItemWriteMode.Mutable`**: Set, update, delete, and read multiple times. Ideal for multi-transaction sessions.
