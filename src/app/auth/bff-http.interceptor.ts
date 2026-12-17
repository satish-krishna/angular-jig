import { HttpErrorResponse, type HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { catchError, throwError } from 'rxjs';
import { AuthSessionService } from './auth-session.service';

export const bffHttpInterceptor: HttpInterceptorFn = (req, next) => {
  const isBffOrApi =
    req.url.startsWith('/bff/') ||
    req.url === '/bff' ||
    req.url.startsWith('/api/') ||
    req.url === '/api';

  if (!isBffOrApi) {
    return next(req);
  }

  const auth = inject(AuthSessionService);
  // Attach X-CSRF: 1 on ALL BFF/API requests (including GET); never attach bearer tokens.
  const securedReq = req.clone({
    withCredentials: true,
    setHeaders: {
      'X-CSRF': '1',
    },
  });

  return next(securedReq).pipe(
    catchError((error: unknown) => {
      if (error instanceof HttpErrorResponse && error.status === 401 && req.url.startsWith('/api/')) {
        void auth.refreshSessionState();
      }
      return throwError(() => error);
    }),
  );
};
