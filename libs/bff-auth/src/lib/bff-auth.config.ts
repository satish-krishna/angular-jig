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
  /**
   * When true, receiving 200 text/html from /bff/session on loopback (127.0.0.1/localhost)
   * enters offline standalone preview mode for static dev/Playwright harnesses.
   * Non-loopback hosts always fail closed regardless of this setting.
   */
  readonly allowLoopbackStandalone: boolean;
  /** Display name shown when in loopback standalone preview mode. */
  readonly standaloneDisplayName: string;
  /** Subtext shown when in loopback standalone preview mode. */
  readonly standaloneSubtext: string;
}

export const DEFAULT_BFF_AUTH_CONFIG: BffAuthConfig = {
  bffBasePath: '/bff',
  protectedPrefixes: ['/bff', '/api'],
  csrfHeaderName: 'X-CSRF',
  csrfHeaderValue: '1',
  signInRoute: '/sign-in',
  allowLoopbackStandalone: false,
  standaloneDisplayName: 'Local Preview',
  standaloneSubtext: 'Standalone mode',
};

export const BFF_AUTH_CONFIG = new InjectionToken<BffAuthConfig>('BFF_AUTH_CONFIG', {
  providedIn: 'root',
  factory: () => DEFAULT_BFF_AUTH_CONFIG,
});
