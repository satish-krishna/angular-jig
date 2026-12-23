import { InjectionToken } from '@angular/core';

export interface BffAuthConfig {
  /** Base path for BFF auth endpoints (default: '/bff'). */
  readonly bffBasePath: string;
  /** Path prefixes that require the X-CSRF header and same-origin credentials (default: ['/bff', '/api']). */
  readonly protectedPrefixes: readonly string[];
  /** Custom CSRF header name (default: 'X-CSRF'). */
  readonly csrfHeaderName: string;
  /** Custom CSRF header value (default: '1'). */
  readonly csrfHeaderValue: string;
  /** Angular route used when guards redirect unauthenticated or anonymous visitors (default: '/sign-in'). */
  readonly signInRoute: string;
}

export const DEFAULT_BFF_AUTH_CONFIG: BffAuthConfig = {
  bffBasePath: '/bff',
  protectedPrefixes: ['/bff', '/api'],
  csrfHeaderName: 'X-CSRF',
  csrfHeaderValue: '1',
  signInRoute: '/sign-in',
};

export const BFF_AUTH_CONFIG = new InjectionToken<BffAuthConfig>('BFF_AUTH_CONFIG', {
  providedIn: 'root',
  factory: () => DEFAULT_BFF_AUTH_CONFIG,
});
