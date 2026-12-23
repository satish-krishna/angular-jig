# BFF

The Backend-for-Frontend that serves the Angular app on one HTTPS origin, runs every OAuth flow on the server, and proxies an explicit list of API routes. The browser holds one opaque `HttpOnly` cookie and never sees a token.

| Project | What it is |
| --- | --- |
| `src/StrictBff.AspNetCore` | The library: sessions, OIDC, guest sessions, the route allowlist, the security middleware. Its [README](src/StrictBff.AspNetCore/README.md) is the configuration reference. |
| `src/BffHost` | The host the app runs on: three lines of `Program.cs` plus `appsettings.json`. |
| `src/DevIdp` | A local OpenID Connect provider (OpenIddict) for development, tests and CI. Refuses to start outside Development. |
| `src/SampleDownstreamApi` | Sample API showing the two modes a downstream API serves. Delete it when you have a real API. |
| `tests/BffHost.Tests` | xUnit tests: security invariants, the route allowlist, refresh resilience, guest app tokens, and the BFF against DevIdp. |

## Run the whole stack

```bash
dotnet dev-certs https --trust     # once per machine
node bff/scripts/dev-stack.mjs     # from the repository root
```

This starts DevIdp (`http://localhost:5100`), the sample API (`http://localhost:5002`), the BFF (`https://localhost:5001`) and `ng serve`. Open `https://localhost:5001`, not port 4200: the BFF serves the SPA and owns the session. Sign in as `commander` / `hero123` or `operator` / `hero123`. Ctrl+C stops everything.

## How a call reaches an API

```mermaid
flowchart LR
    Browser["Angular SPA<br/>(cookie only)"] -->|"/api/... + X-CSRF"| BFF
    BFF -->|"listed route?<br/>no: 404 route_not_listed"| Policy{Session}
    Policy -->|"signed in"| UserToken["user's access token"]
    Policy -->|"guest"| AppToken["BFF's client-credentials token"]
    UserToken --> API[Downstream API]
    AppToken --> API
```

- Signed-in calls carry the user's own access token, refreshed on the server. Only `invalid_grant` ends a session; an unreachable IdP gives `503 token_refresh_unavailable` once the current token expires.
- Guest calls carry the BFF's own client-credentials token, the same for every guest (ADR-0004). A guest's own data lives in its BFF session (`/bff/session/items/{key}`), and it survives sign-in.
- Every cookie is `__Host-Http-`, `HttpOnly`, `Secure`, `SameSite=Strict`.

## Add an API route

Add an entry to `Bff:ApiRoutes` in `src/BffHost/appsettings.json`: exact path (parameters like `{id}` are fine), methods, policy. Catch-alls are refused at startup. Anything not listed gets `404 route_not_listed`, and the BFF log names the path and method to add. If guests may call it, the API must return only data every guest may see when it receives the app token (`sub == azp`).

## Verify

```bash
dotnet test bff/BffHost.sln                  # all BFF tests
node bff/scripts/check-bff-security.mjs      # static guardrails
node bff/scripts/check-csp-nonces.mjs        # CSP in a real browser (needs npm run build + Release build)
node bff/scripts/e2e-auth.mjs                # full auth flow in Chromium against DevIdp
E2E_IDP=keycloak node bff/scripts/e2e-auth.mjs   # same, against Keycloak (docker compose -f bff/docker-compose.yml up -d keycloak)
```

The browser scripts need `npm run build` and `dotnet build bff/BffHost.sln -c Release` first. CI runs the DevIdp end-to-end test on every pull request and the Keycloak run nightly.

## Configuration you must set for a real deployment

- `Bff:Oidc:Authority`, `Bff:Oidc:ClientId`, and `Bff:Oidc:ClientSecret` from a secret store. The BFF will not start without a secret, and outside Development it rejects the committed placeholder and `RequireHttpsMetadata = false`.
- The IdP client: Authorization Code with PKCE, refresh tokens, and `client_credentials` for guests, with the app token's `sub` equal to the client id (RFC 9068).
- `Bff:ApiRoutes` and `Bff:DownstreamApiBaseUrl`.
- More than one instance needs shared stores for sessions, login transactions, the refresh lock and the `jti` replay cache, plus a shared Data Protection key ring. Not built yet: [ADR-0001](../docs/adr/0001-bff-single-origin-token-isolation.md).

## Remove the samples

The library and `BffHost` do not depend on the samples. Three tools do, so removing `src/SampleDownstreamApi` today means changing them too: `scripts/dev-stack.mjs` and `scripts/e2e-auth.mjs` start it and call its routes, and `tests/BffHost.Tests` references it for `SampleApiTestFactory` and `SampleApi_ServesUserAndAppTokens_AndRefusesTheAppTokenOnUserEndpoints`. Then remove it from `BffHost.sln`, replace the four sample entries in `Bff:ApiRoutes`, and drop the `guest-notes` key under `Bff:SessionData:ClientAllowedKeys` if nothing uses it.

## Decisions

[ADR-0001](../docs/adr/0001-bff-single-origin-token-isolation.md) token isolation and server-side sessions · [ADR-0002](../docs/adr/0002-strict-cookies-and-callback-trampoline.md) cookies and the callback trampoline · [ADR-0003](../docs/adr/0003-ui-only-bff-access-and-exceptions.md) the UI-only guard and route allowlist · [ADR-0004](../docs/adr/0004-dual-lazy-eager-guest-sessions-and-upgrade.md) guest sessions and the app token · [design](../docs/bff-oauth-guest-design.md) · [concept](../docs/bff-oauth-guest-concept.md)
