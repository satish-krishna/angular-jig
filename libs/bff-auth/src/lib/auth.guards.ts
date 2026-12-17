import { inject } from '@angular/core';
import { Router, type CanActivateFn } from '@angular/router';
import { AuthSessionService } from './auth-session.service';
import { BFF_AUTH_CONFIG } from './bff-auth.config';

export const requireAuthenticatedGuard: CanActivateFn = (_route, state) => {
  const auth = inject(AuthSessionService);
  if (auth.isAuthenticated() || auth.isStandalone()) {
    return true;
  }

  const config = inject(BFF_AUTH_CONFIG);
  const router = inject(Router);
  return router.createUrlTree([config.signInRoute], {
    queryParams: { returnUrl: state.url },
  });
};

export const requireGuestOrAuthGuard: CanActivateFn = (_route, state) => {
  const auth = inject(AuthSessionService);
  if (auth.isAuthenticated() || auth.isGuest() || auth.isStandalone()) {
    return true;
  }

  const config = inject(BFF_AUTH_CONFIG);
  const router = inject(Router);
  return router.createUrlTree([config.signInRoute], {
    queryParams: { returnUrl: state.url, allowGuest: '1' },
  });
};
