import { provideHttpClient, withInterceptors } from '@angular/common/http';
import {
  type EnvironmentProviders,
  inject,
  makeEnvironmentProviders,
  provideAppInitializer,
} from '@angular/core';
import { AuthSessionService } from './auth-session.service';
import {
  BFF_AUTH_CONFIG,
  DEFAULT_BFF_AUTH_CONFIG,
  type BffAuthConfig,
} from './bff-auth.config';
import { bffHttpInterceptor } from './bff-http.interceptor';

/**
 * Drop-in provider registering BFF auth configuration, HttpClient with the X-CSRF interceptor,
 * and automatic session bootstrap via provideAppInitializer.
 */
export function provideBffAuth(config: Partial<BffAuthConfig> = {}): EnvironmentProviders {
  const merged: BffAuthConfig = {
    ...DEFAULT_BFF_AUTH_CONFIG,
    ...config,
  };

  return makeEnvironmentProviders([
    { provide: BFF_AUTH_CONFIG, useValue: merged },
    provideHttpClient(withInterceptors([bffHttpInterceptor])),
    provideAppInitializer(() => inject(AuthSessionService).bootstrap()),
  ]);
}
