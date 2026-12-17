import { provideHttpClient, withInterceptors } from '@angular/common/http';
import {
  ApplicationConfig,
  inject,
  provideAppInitializer,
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
import { routes } from './app.routes';
import { AuthSessionService } from './auth/auth-session.service';
import { bffHttpInterceptor } from './auth/bff-http.interceptor';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideHttpClient(withInterceptors([bffHttpInterceptor])),
    provideAppInitializer(() => inject(AuthSessionService).bootstrap()),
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
