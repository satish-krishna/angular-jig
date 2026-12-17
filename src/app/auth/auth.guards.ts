import { inject } from '@angular/core';
import { Router, type CanActivateFn } from '@angular/router';
import { AuthSessionService } from './auth-session.service';

export const requireAuthenticatedGuard: CanActivateFn = (_route, state) => {
  const auth = inject(AuthSessionService);
  if (auth.isAuthenticated() || auth.isStandalone()) {
    return true;
  }

  const router = inject(Router);
  return router.createUrlTree(['/sign-in'], {
    queryParams: { returnUrl: state.url },
  });
};

export const requireGuestOrAuthGuard: CanActivateFn = (_route, state) => {
  const auth = inject(AuthSessionService);
  if (auth.isAuthenticated() || auth.isGuest() || auth.isStandalone()) {
    return true;
  }

  const router = inject(Router);
  return router.createUrlTree(['/sign-in'], {
    queryParams: { returnUrl: state.url, allowGuest: '1' },
  });
};
