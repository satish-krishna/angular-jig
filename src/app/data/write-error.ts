import { HttpErrorResponse } from '@angular/common/http';

/**
 * What to tell the user when the API refuses a write. The service rejects with the HttpErrorResponse,
 * so the screen decides the wording; this keeps that wording the same everywhere.
 */
export function describeWriteFailure(error: unknown, action: string): string {
  if (!(error instanceof HttpErrorResponse)) return `${action}.`;
  if (error.status === 401) return 'Sign in to make changes.';
  if (error.status === 403) return 'You do not have permission to make this change.';
  if (error.status === 400 || error.status === 422) {
    return 'The server rejected these values. Check them and try again.';
  }
  return `${action} (${error.status > 0 ? error.status : 'no response'}).`;
}
