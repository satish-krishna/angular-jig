# `@angular-jig/bff-auth`

Drop-in Angular 20+ authentication client designed for [`StrictBff.AspNetCore`](../../bff/src/StrictBff.AspNetCore/README.md).

## Features

- **Zero tokens in browser JS or Web Storage** — relies solely on the BFF's `HttpOnly`, `Secure`, `SameSite=Strict` `__Host-` session cookie.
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

```ts
// Scope the session to a single named transaction (immutable once set):
await auth.setSessionItem('tx.primary', 'order-100', 'writeOnce');
const tx = await auth.getSessionItem('tx.primary'); // readable multiple times

// Or track a mutable key across multiple transactions:
await auth.setSessionItem('tx.active', 'step-1', 'mutable');
await auth.setSessionItem('tx.active', 'step-2', 'mutable');
await auth.removeSessionItem('tx.active');
```
