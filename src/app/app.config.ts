import {
  ApplicationConfig,
  provideBrowserGlobalErrorListeners,
} from '@angular/core';
import { provideRouter } from '@angular/router';
import { provideSpartanHlm } from '@spartan-ng/helm/utils';
import { provideIcons } from '@ng-icons/core';
import {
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
    provideBffAuth({
      signInRoute: '/sign-in',
      allowLoopbackStandalone: true,
      standaloneDisplayName: 'Hero Command',
      standaloneSubtext: 'admin@heroops.local',
    }),
    provideRouter(routes),
    provideSpartanHlm(),
    provideIcons({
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
