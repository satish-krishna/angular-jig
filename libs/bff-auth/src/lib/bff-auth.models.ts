export type SessionKind = 'anonymous' | 'guest' | 'authenticated' | 'standalone';

export interface GuestPolicy {
  readonly enabled: boolean;
  readonly mode: 'lazy' | 'eager';
  readonly autoCreateOnApiWrite: boolean;
}

export interface UserProfile {
  readonly subject: string;
  readonly name: string | null;
  readonly email: string | null;
  readonly roles: readonly string[];
}

export interface BffSessionResponse {
  readonly kind: 'anonymous' | 'guest' | 'authenticated';
  readonly publicSessionId: string | null;
  readonly guestId: string | null;
  readonly user: UserProfile | null;
  readonly expiresAt: string | null;
  readonly guestPolicy: GuestPolicy;
  readonly loginUrl: string;
  readonly guestUpgradeStatus?: string | null;
}

export interface BffLogoutResponse {
  readonly endSessionUrl: string | null;
}

export interface AuthSessionState {
  readonly kind: SessionKind;
  readonly publicSessionId: string | null;
  readonly guestId: string | null;
  readonly user: UserProfile | null;
  readonly expiresAt: string | null;
  readonly guestPolicy: GuestPolicy;
  readonly loginUrl: string;
  readonly guestUpgradeStatus: string | null;
  readonly bffUnavailable: boolean;
}
