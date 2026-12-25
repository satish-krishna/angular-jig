# ADR-0005: Integrating BFF Auth with `angular-jig`'s Constitution and Offline Browser Gates

Status: Accepted in part; decision 2 superseded 2026-12-23
Date: 2026-12-17

## Context

`angular-jig` enforces 28 mechanical house rules across four planes (sealed UI vocabulary, strict MVVM component shape, layout grammar, and modern Angular control flow) plus five automated verification gates (`check:boot`, `check:interaction`, `check:responsive`, `check:contrast`, and `check:wiring`). Its `.claude/hooks/protect-enforcement.mjs` guard makes `harness/` and the lint configuration read-only so application work cannot widen or silence the rules.

Inspecting `harness/gate/check-boot.mjs` and `harness/playwright/serve-and-visit.mjs` reveals three concrete constraints any BFF integration must honor without touching `harness/`:

1. **MVVM & wiring rules**: Feature components cannot hold signals (`no-state-outside-view-model`), cannot inject any `*Service` (`no-feature-inject-data`), and cannot call `.subscribe()` (`no-component-subscribe`). Presentational components under `src/app/ui/` cannot inject anything at all (`no-presentational-inject`). Every public ViewModel member must be referenced by a template (`check:wiring`).
2. **Offline static harness server**: `check:boot`, `check:interaction`, and `check:responsive` serve `dist/angular-jig/browser` via Node's `serveStatic(DIST, { spaFallback: true })` on `http://127.0.0.1:<ephemeral-port>` with **no `BffHost` running**. Under `serveStatic`, `GET /bff/session` returns `200 OK` with `Content-Type: text/html` (`index.html`). Blindly calling `HttpClient.get<Session>('/bff/session')` would fail `JSON.parse`, log a `console.error`, and fail `check:boot` immediately.
3. **Automated route visit and button-click sweep**: `check:boot` visits all seven routes (`dashboard`, `roster`, `detail/11`, `missions`, `threats`, `recruit`, `settings`) and clicks up to 14 visible enabled buttons per route, failing on any uncaught `pageerror` or `console.error`.

## Decision

Structure the Angular BFF client layer to satisfy both the 28-rule constitution and the untouched offline Playwright harness while failing closed in all real deployments:

### 1. Constitution-compliant Angular auth layer

> **Partly superseded.** `isStandalone` and the "and local loopback `standalone`" clauses of the two guards below were removed with the standalone mode (see decision 2). Today the guards allow `authenticated` (`requireAuthenticatedGuard`) or `guest` and `authenticated` (`requireGuestOrAuthGuard`), and nothing else. The session service, interceptor and guards now live in `libs/bff-auth/`, not `src/app/auth/`, and `provideBffAuth` registers them. The rest of this decision stands. The text below is the historical record.

- **`src/app/auth/auth-session.service.ts`** (singleton service):
  - Holds private writable signals (`#state`, `#justLoggedOut`) and exposes readonly computed signals (`kind`, `isAuthenticated`, `isGuest`, `isAnonymous`, `isStandalone`, `user`, `guestPolicy`).
  - Uses native `fetch('/bff/session', { headers: { 'X-CSRF': '1', Accept: 'application/json' } })` inside `bootstrap()` (registered via `provideAppInitializer` in `src/app/app.config.ts`) so it can inspect `response.status` and `Content-Type` cleanly without throwing JSON parse console errors.
  - Exposes `login(returnUrl?)`, `startGuest()`, `logout()`, and `refreshSessionState()`.
- **`src/app/auth/bff-http.interceptor.ts`** (functional `HttpInterceptorFn`):
  - Attaches `X-CSRF: 1` to every same-origin request targeting `/bff/*` or `/api/*` (both `GET` and mutating methods).
  - Never touches cookies or `Authorization` headers.
  - On `401` from `/api/*`, triggers a debounced `AuthSessionService.refreshSessionState()` rather than initiating a redirect loop.
- **`src/app/auth/auth.guards.ts`** (functional `CanActivateFn`):
  - `requireAuthenticatedGuard` (applied to `recruit`, `settings`): allows `authenticated` (and local loopback `standalone`); otherwise redirects to `/sign-in?returnUrl=...` (a clean UI screen explaining that signing in upgrades the guest session and returns to `returnUrl`).
  - `requireGuestOrAuthGuard` (applied to `dashboard`, `roster`, `detail/:id`, `missions`, `threats`): allows `guest`, `authenticated` (and local loopback `standalone`); in `lazy` mode when `anonymous`, presents a clean choice to sign in or continue as guest.
- **Strict MVVM separation**:
  - `AppShellViewModel` (`src/app/app-shell.view-model.ts`) and feature `*ViewModel`s inject `AuthSessionService` and project computed signals and action methods to their templates.
  - Feature components never inject `AuthSessionService` directly and never call `.subscribe()`.
  - Any session badge, guest upgrade banner, or sign-in prompt component placed under `src/app/ui/` takes signal `input()`s and emits `output()`s only (zero `inject()`).
  - Any new icons (such as login/logout/user icons from `@ng-icons/lucide`) are registered in `provideIcons(...)` in `src/app/app.config.ts` and rendered via standalone `NgIcon`.

### 2. Loopback-only `standalone` mode for the untouched Playwright harness (fail-closed elsewhere)

> **Superseded.** The standalone mode, its config options (`allowLoopbackStandalone`, `standaloneDisplayName`, `standaloneSubtext`) and `isStandalone` were removed when the sample screens moved onto the API. On loopback with no BFF session the app is signed out, exactly as on any other host. The text below is the historical record.

When `AuthSessionService.bootstrap()` calls `GET /bff/session`:

- **`200 OK` with `Content-Type: application/json`**: Real **BFF mode**. Session state (`anonymous` | `guest` | `authenticated`) comes strictly from `BffHost`.
- **`200 OK` with `Content-Type: text/html` AND `window.location.hostname` is `127.0.0.1` or `localhost`**: Enters **`standalone` (offline harness) mode** with zero `console.error` output. Existing routes render their in-memory demo data unchanged, guards allow navigation so `check:boot`, `check:interaction`, `check:responsive`, and `check:contrast` exercise all seven routes cleanly, and clicking Sign In / Sign Out triggers an in-app status notice instead of navigating away to a broken `serveStatic` URL.
- **Any non-2xx response (`4xx`/`5xx`), network error, OR non-JSON response on any non-loopback host**: **Fails closed** to `anonymous` (`bffUnavailable = true`), never entering `standalone`. Real authorization always lives on `BffHost` and `SampleDownstreamApi`, so client-side standalone mode never grants backend access.

### 3. Dedicated BFF end-to-end Playwright suite

> **Partly superseded.** The separate suite exists as `bff/scripts/e2e-auth.mjs` and runs against DevIdp or Keycloak. The harness did not stay untouched: `check:boot`, `check:interaction` and `check:responsive` now start the real stack (DevIdp, `AppApi` and `BffHost`) instead of a static server. `SampleDownstreamApi` is now `AppApi` ([ADR-0006](0006-app-api-and-generated-contracts.md)). The text below is the historical record.

Keep `harness/` completely read-only and add a separate BFF E2E verification suite (for example `npm run check:bff` or `bff/tests/`) that boots `BffHost` + `SampleDownstreamApi` + Keycloak (or the in-process OIDC IdP) to test real `SameSite=Strict` cookies, PKCE login, guest-to-user upgrade, and protected routes end-to-end in Chromium.

## Consequences

> **Partly superseded.** With the standalone mode gone, three points below no longer hold: the harness was modified, there is no loopback detection branch, and `npm start` alone shows a signed-out app whose data calls fail. Run the whole stack with `node bff/scripts/dev-stack.mjs`. The local UI checks now need .NET 10, so they are no longer zero-setup.

### Positive

- Zero modifications to `harness/`, `.claude/hooks/`, or ESLint/Stylelint configs — `angular-jig`'s 28 rules and 5 browser checks stay 100% intact and green.
- Auth UI components are held to the exact same SpartanNG, BEM triad, MVVM, contrast, responsive, and wiring standards as the rest of Hero Ops Console.
- Production deployments fail closed on any `/bff/session` misconfiguration while local offline static checks remain zero-setup and zero-noise.

### Negative

- `AuthSessionService` carries a small, explicit loopback-only detection branch (`standalone` vs BFF mode) that must remain strictly gated to `127.0.0.1`/`localhost` + `200 text/html` and covered by unit tests.
- Running `npm start` alone exercises standalone mode; testing real auth requires starting `BffHost` (`dotnet run --project bff/src/BffHost`) in front of `ng serve`.

## Rejected alternatives

- **Modifying `harness/playwright/serve-and-visit.mjs` to mock `/bff/session` or ignore console errors**: Violates `angular-jig`'s core rule that the enforcement harness is read-only and cannot be widened to accommodate app changes.
- **Having `requireAuthenticatedGuard` immediately call `window.location.assign('/bff/login')`**: Causes navigation failures during automated route sweeps and risks redirect loops when the IdP returns an error; routing to a dedicated `/sign-in` screen gives explicit user control and clean error display.
- **Injecting `AuthSessionService` directly into routed components**: Violates `no-feature-inject-data` and breaks MVVM symmetry across `angular-jig`.
