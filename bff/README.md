# BFF

The Backend-for-Frontend that serves the Angular app on one HTTPS origin, runs every OAuth flow on the server, and proxies an explicit list of API routes. The browser holds one opaque `HttpOnly` cookie and never sees a token.

| Project | What it is |
| --- | --- |
| `src/StrictBff.AspNetCore` | The library: sessions, OIDC, guest sessions, the route allowlist, the security middleware. Its [README](src/StrictBff.AspNetCore/README.md) is the configuration reference. |
| `src/BffHost` | The host the app runs on: three lines of `Program.cs` plus `appsettings.json`. |
| `src/DevIdp` | A local OpenID Connect provider (OpenIddict) for development, tests and CI. Refuses to start outside Development. |
| `src/AppApi` | The application's own API, with EF Core and SQLite. It validates the BFF's tokens, serves `/api/me` and `/api/public/ping`, and hosts one generated module per entity under `Entities/`. Your endpoints go here. |
| `src/AppApi.Contracts.Generator` | A Roslyn source generator. It compiles the committed `AppApi/Contracts/*.schema.json` into the `<Entity>` and `<Entity>Write` C# records. |
| `tests/BffHost.Tests` | xUnit tests: security invariants, the route allowlist, refresh resilience, guest app tokens, and the BFF against DevIdp. |

## Run the whole stack

```bash
dotnet dev-certs https --trust     # once per machine
node bff/scripts/dev-stack.mjs     # from the repository root
```

This starts DevIdp (`http://localhost:5100`), `AppApi` (`http://localhost:5002`), the BFF (`https://localhost:5001`) and `ng serve`. Open `https://localhost:5001`, not port 4200: the BFF serves the SPA and owns the session. Sign in as `commander` / `dev-password` or `operator` / `dev-password`. Ctrl+C stops everything. After you generate a new entity, delete the gitignored `bff/src/AppApi/App_Data/app.db`: `EnsureCreated` never alters a database that already has tables, so `AppApi` stops at startup, naming the file and the missing tables, until you do. Development reseeds the new file.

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

## AppApi and its data

Behind the BFF, `AppApi` serves shared team data: guests read it, signed-in users write it (`ReadData` and `WriteData` policies; the guest app token is refused on writes). Each entity is a generated `IEntityModule` (EF model, five endpoints, seed loader, reference pruning), listed in `Entities/EntityRegistry.g.cs`, so `Program.cs` names no entity. The request and write types are C# records generated at build from `Contracts/<entity>.schema.json`, which `npm run contracts` derives from the zod schemas in the SPA, and every POST and PUT body is validated against that same JSON Schema. Add an entity with `ng generate slice --spec specs/<entity>.json`; it writes the module, its tests, the contract, the registry line and the `Bff:ApiRoutes` entries together. The reasoning is in [ADR-0006](../docs/adr/0006-app-api-and-generated-contracts.md).

Storage is SQLite at `App_Data/app.db` (`ConnectionStrings:App`). Every environment creates the schema at startup and refuses to start when an existing file lacks a table the model needs; only Development seeds empty tables. The e2e and the UI gates use a throwaway file.

## Add an API route

The slice generator writes the routes for an entity. For anything else, add an entry to `Bff:ApiRoutes` in `src/BffHost/appsettings.json`: exact path (parameters like `{id}` are fine), methods, policy. Catch-alls are refused at startup. Anything not listed gets `404 route_not_listed`, and the BFF log names the path and method to add. If guests may call it, the API must return only data every guest may see when it receives the app token (`sub == azp`).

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

The library and `BffHost` do not depend on the samples. `AppApi` is the permanent API, and `api-public-ping` and `api-me` are permanent routes, not samples; the e2e and the tooling use them. The `guest-drafts` key under `Bff:SessionData:ClientAllowedKeys` is infrastructure too: it is the worked example of per-guest session data. What goes is the sample entities (the specs `samples.json` names), their `AppApi/Entities/*` folders, contracts and tests, and their `Bff:ApiRoutes` entries, together with the hand-written screens `samples.json` lists. `npm run check:removable` deletes all of it in a scratch copy and runs the BFF tests and the e2e there, so a sample that infrastructure depends on fails the gate.

## Decisions

[ADR-0001](../docs/adr/0001-bff-single-origin-token-isolation.md) token isolation and server-side sessions · [ADR-0002](../docs/adr/0002-strict-cookies-and-callback-trampoline.md) cookies and the callback trampoline · [ADR-0003](../docs/adr/0003-ui-only-bff-access-and-exceptions.md) the UI-only guard and route allowlist · [ADR-0004](../docs/adr/0004-dual-lazy-eager-guest-sessions-and-upgrade.md) guest sessions and the app token · [design](../docs/bff-oauth-guest-design.md) · [concept](../docs/bff-oauth-guest-concept.md)
