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

export type SessionItemWriteMode = 'writeOnce' | 'mutable';

export interface SessionItem {
  readonly key: string;
  readonly value: string;
  readonly mode: SessionItemWriteMode;
  readonly createdAt: string;
  readonly updatedAt: string;
}

export type SessionItemWriteStatus =
  | 'created'
  | 'updated'
  | 'already_set'
  | 'capacity_reached'
  | 'forbidden'
  | 'unauthorized'
  | 'invalid'
  | 'error';

export interface SessionItemWriteResult {
  readonly ok: boolean;
  readonly status: SessionItemWriteStatus;
  readonly item?: SessionItem;
  readonly error?: string;
}

export interface SessionItemDeleteResult {
  readonly ok: boolean;
  readonly status: 'deleted' | 'not_found' | 'immutable_write_once' | 'unauthorized' | 'forbidden' | 'error';
  readonly error?: string;
}
