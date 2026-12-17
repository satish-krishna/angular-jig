import { HttpErrorResponse, type HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { catchError, throwError } from 'rxjs';
import { AuthSessionService } from './auth-session.service';
import { BFF_AUTH_CONFIG } from './bff-auth.config';

export const bffHttpInterceptor: HttpInterceptorFn = (req, next) => {
  const config = inject(BFF_AUTH_CONFIG);
  const matchesProtectedPrefix = config.protectedPrefixes.some((prefix) => {
    const normalized = prefix.replace(/\/+$/, '');
    return req.url === normalized || req.url.startsWith(`${normalized}/`);
  });

  if (!matchesProtectedPrefix) {
    return next(req);
  }

  const auth = inject(AuthSessionService);
  const bffBase = config.bffBasePath.replace(/\/+$/, '');
  const isBffControlEndpoint = req.url === bffBase || req.url.startsWith(`${bffBase}/`);

  // Attach configured CSRF header on ALL BFF/API requests (including GET); never attach bearer tokens.
  const securedReq = req.clone({
    withCredentials: true,
    setHeaders: {
      [config.csrfHeaderName]: config.csrfHeaderValue,
    },
  });

  return next(securedReq).pipe(
    catchError((error: unknown) => {
      if (error instanceof HttpErrorResponse && error.status === 401 && !isBffControlEndpoint) {
        void auth.refreshSessionState();
      }
      return throwError(() => error);
    }),
  );
};
