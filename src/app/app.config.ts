import {
  ApplicationConfig,
  provideAppInitializer,
  provideBrowserGlobalErrorListeners,
} from '@angular/core';
import { provideRouter } from '@angular/router';
import { provideSpartanHlm } from '@spartan-ng/helm/utils';
import { provideIcons } from '@ng-icons/core';
import {
  lucideHouse,
  lucideLayoutDashboard,
  lucideUsers,
  lucideTarget,
  lucideShieldAlert,
  lucideUserPlus,
  lucideSettings,
  lucideSun,
  lucideMoon,
  lucideSearch,
  lucideBell,
  lucidePencil,
  lucideTrash2,
  lucideCrosshair,
  lucideChevronLeft,
  lucideChevronDown,
  lucideUserCheck,
  lucideActivity,
  lucideZap,
  lucidePlus,
  lucideFlag,
  lucideLogIn,
  lucideLogOut,
  lucideUser,
} from '@ng-icons/lucide';
import { provideBffAuth } from '@angular-jig/bff-auth';
import { routes } from './app.routes';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    // Zod must be told not to use eval before any schema exists; see zod-config.ts.
    provideAppInitializer(() => import('./zod-config')),
    provideBffAuth({
      signInRoute: '/sign-in',
    }),
    provideRouter(routes),
    provideSpartanHlm(),
    provideIcons({
      lucideHouse,
      lucideLayoutDashboard,
      lucideUsers,
      lucideTarget,
      lucideShieldAlert,
      lucideUserPlus,
      lucideSettings,
      lucideSun,
      lucideMoon,
      lucideSearch,
      lucideBell,
      lucidePencil,
      lucideTrash2,
      lucideCrosshair,
      lucideChevronLeft,
      lucideChevronDown,
      lucideUserCheck,
      lucideActivity,
      lucideZap,
      lucidePlus,
      lucideFlag,
      lucideLogIn,
      lucideLogOut,
      lucideUser,
    }),
  ],
};
