export { BFF_AUTH_CONFIG, DEFAULT_BFF_AUTH_CONFIG, type BffAuthConfig } from './lib/bff-auth.config';
export {
  type AuthSessionState,
  type BffLogoutResponse,
  type BffSessionResponse,
  type GuestPolicy,
  type SessionItem,
  type SessionItemDeleteResult,
  type SessionItemWriteMode,
  type SessionItemWriteResult,
  type SessionItemWriteStatus,
  type SessionKind,
  type UserProfile,
} from './lib/bff-auth.models';
export { AuthSessionService, normalizeLocalReturnUrl } from './lib/auth-session.service';
export { bffHttpInterceptor } from './lib/bff-http.interceptor';
export { requireAuthenticatedGuard, requireGuestOrAuthGuard } from './lib/auth.guards';
export { provideBffAuth } from './lib/provide-bff-auth';
