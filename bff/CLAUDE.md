# Working in bff/

The BFF is security code. A change here is judged by what it lets a browser, a downstream API or an attacker do, not by whether it compiles. Read [README.md](README.md) for the layout and commands, and the ADRs under `docs/adr/` before changing behavior they record.

## Invariants

Each of these is tested. If a change needs one of them to move, say so and stop; do not edit the test to match.

- **No token reaches the browser.** Not in a response body, a header, a URL, or the logout redirect (no `id_token_hint`).
- **Confidential client, always.** Every token-endpoint call authenticates through `OidcClientService.AddClientAuthentication`. Do not add a second code path; `private_key_jwt` plugs in there.
- **Only listed API routes are forwarded.** `Bff:ApiRoutes` entries are exact paths with methods. Never add a catch-all, and never let an unlisted `/api/` request fall through to the SPA dev proxy or the SPA fallback.
- **Only `invalid_grant` ends a session.** Every other refresh failure keeps it.
- **Every cookie is `__Host-Http-`, `HttpOnly`, `Secure`, `SameSite=Strict`**, written through `BffCookieService`.
- **Guests belong to the BFF.** A guest's downstream call carries the BFF's client-credentials token and nothing that identifies the guest. Per-guest data lives in the BFF session, never downstream keyed by `sub`, which every guest shares.
- **Every `/bff` and `/api` endpoint declares its guard**: `RequireUiXhr()` or an explicit `AllowProtocolException(...)`. `check-bff-security.mjs` rejects one that does neither.

## Working method

- Test first. Write the failing test, run it, watch it fail for the reason you expect, then change the code. A test written after the code proves nothing until you have broken the code once and watched the test go red.
- Prefer a test that crosses the real seam: the BFF against DevIdp (`DevIdpTestFactory`), real tokens presented to `AppApi` (`AppApiTestFactory`), or the browser (`scripts/e2e-auth.mjs`). The hand-written fake IdP (`InProcessOidcHandler`) is for failure injection, not for proving protocol behavior.
- `BffTestAppFactory` runs in `Production` by default and removes `appsettings.json`, so a test states every setting it depends on.
- Sample code (the sample `ApiRoutes`, the `guest-drafts` key) must stay removable. `AppApi` itself is the permanent API, not a sample. Never make the library or `BffHost` depend on a sample.

## Done means

```bash
dotnet test bff/BffHost.sln
node bff/scripts/check-bff-security.mjs
npm run build && dotnet build bff/BffHost.sln -c Release
node bff/scripts/check-csp-nonces.mjs
node bff/scripts/e2e-auth.mjs                     # DevIdp
E2E_IDP=keycloak node bff/scripts/e2e-auth.mjs    # when Docker is available; say so if it is not
```

When a decision recorded in an ADR changes, update the ADR in the same commit and say what was rejected and why.
