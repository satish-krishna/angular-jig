# `@angular-jig/bff-auth`

Drop-in Angular 20+ authentication client designed for [`StrictBff.AspNetCore`](../../bff/src/StrictBff.AspNetCore/README.md).

## Features

- **Zero tokens in browser JS or Web Storage** — relies solely on the BFF's `HttpOnly`, `Secure`, `SameSite=Strict` `__Host-Http-` session cookie.
- **Single-call setup** via `provideBffAuth(...)` (registers `HttpClient` with `bffHttpInterceptor`, `provideAppInitializer`, and `BFF_AUTH_CONFIG`).
- **Dual lazy & eager guest sessions** driven by the BFF's `GET /bff/session` `guestPolicy`.
- **Functional route guards**: `requireAuthenticatedGuard` and `requireGuestOrAuthGuard`.
- **Signal-first `AuthSessionService`**: readonly computed signals with zero RxJS `.subscribe()` required in components or ViewModels.

## Quick start

```ts
// app.config.ts
import { ApplicationConfig } from '@angular/core';
import { provideRouter } from '@angular/router';
import { provideBffAuth } from '@angular-jig/bff-auth';
import { routes } from './app.routes';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBffAuth({
      signInRoute: '/sign-in',
      allowLoopbackStandalone: true,
    }),
    provideRouter(routes),
  ],
};
```

```ts
// app.routes.ts
import { Routes } from '@angular/router';
import { requireAuthenticatedGuard, requireGuestOrAuthGuard } from '@angular-jig/bff-auth';

export const routes: Routes = [
  { path: 'dashboard', canActivate: [requireGuestOrAuthGuard], loadComponent: () => ... },
  { path: 'settings', canActivate: [requireAuthenticatedGuard], loadComponent: () => ... },
];
```

## Session key/value scoping (`writeOnce` vs `mutable`)

Write mode and allowed keys are configured on the BFF (`Bff:SessionData:ClientAllowedKeys`); the browser only supplies the value:

```ts
// Write to a BFF-allowlisted key (returns BFF-enforced mode: 'writeOnce' or 'mutable'):
const result = await auth.setSessionItem('tx.primary', 'order-100');
const tx = await auth.getSessionItem('tx.primary');
await auth.removeSessionItem('tx.active'); // 409 Conflict if configured as writeOnce
```
