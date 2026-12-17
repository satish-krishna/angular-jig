import { DOCUMENT } from '@angular/common';
import { Injectable, computed, inject, signal } from '@angular/core';
import type {
  AuthSessionState,
  BffLogoutResponse,
  BffSessionResponse,
} from './auth-session.models';

const DEFAULT_GUEST_POLICY = {
  enabled: true,
  mode: 'lazy' as const,
  autoCreateOnApiWrite: true,
};

const INITIAL_STATE: AuthSessionState = {
  kind: 'anonymous',
  publicSessionId: null,
  guestId: null,
  user: null,
  expiresAt: null,
  guestPolicy: DEFAULT_GUEST_POLICY,
  loginUrl: '/bff/login',
  guestUpgradeStatus: null,
  bffUnavailable: false,
};

@Injectable({ providedIn: 'root' })
export class AuthSessionService {
  private readonly document = inject(DOCUMENT);
  private readonly view = this.document.defaultView;

  private readonly state = signal<AuthSessionState>(INITIAL_STATE);
  private readonly justLoggedOut = signal(false);
  private readonly notice = signal<string | null>(null);
  private refreshInFlight: Promise<void> | null = null;

  readonly kind = computed(() => this.state().kind);
  readonly isAuthenticated = computed(() => this.state().kind === 'authenticated');
  readonly isGuest = computed(() => this.state().kind === 'guest');
  readonly isAnonymous = computed(() => this.state().kind === 'anonymous');
  readonly isStandalone = computed(() => this.state().kind === 'standalone');
  readonly user = computed(() => this.state().user);
  readonly guestId = computed(() => this.state().guestId);
  readonly guestPolicy = computed(() => this.state().guestPolicy);
  readonly bffUnavailable = computed(() => this.state().bffUnavailable);
  readonly statusNotice = computed(() => this.notice());

  readonly displayName = computed(() => {
    const current = this.state();
    if (current.kind === 'authenticated') {
      return current.user?.name || current.user?.email || current.user?.subject || 'Signed-in Operator';
    }
    if (current.kind === 'guest') {
      return 'Guest Operator';
    }
    if (current.kind === 'standalone') {
      return 'Hero Command';
    }
    return 'Visitor';
  });

  readonly displaySubtext = computed(() => {
    const current = this.state();
    if (current.kind === 'authenticated') {
      return current.user?.email || 'Authenticated session';
    }
    if (current.kind === 'guest') {
      return current.guestId ? `Guest · ${current.guestId.slice(0, 14)}` : 'Guest session';
    }
    if (current.kind === 'standalone') {
      return 'admin@heroops.local';
    }
    return current.bffUnavailable ? 'Auth service unavailable' : 'Not signed in';
  });

  readonly initials = computed(() => {
    const name = this.displayName().trim();
    if (!name) return 'HC';
    const parts = name.split(/\s+/).filter(Boolean);
    if (parts.length === 1) return parts[0].slice(0, 2).toUpperCase();
    return (parts[0][0] + parts[parts.length - 1][0]).toUpperCase();
  });

  async bootstrap(): Promise<void> {
    await this.fetchSessionState(true);
  }

  async refreshSessionState(): Promise<void> {
    if (this.refreshInFlight) {
      return this.refreshInFlight;
    }

    this.refreshInFlight = this.fetchSessionState(false).finally(() => {
      this.refreshInFlight = null;
    });
    return this.refreshInFlight;
  }

  login(returnUrl?: string): void {
    if (this.isStandalone()) {
      this.notice.set('Running in offline standalone preview (start BffHost for OAuth PKCE login).');
      return;
    }

    const target = normalizeLocalReturnUrl(returnUrl ?? this.currentPath());
    const loginPath = `${this.state().loginUrl}?returnUrl=${encodeURIComponent(target)}`;
    this.view?.location.assign(loginPath);
  }

  async startGuest(): Promise<boolean> {
    if (this.isStandalone()) {
      this.notice.set('Guest sessions are managed by BffHost when running with the backend.');
      return true;
    }

    const fetchFn = this.view?.fetch?.bind(this.view);
    if (!fetchFn) return false;

    try {
      const response = await fetchFn('/bff/guest', {
        method: 'POST',
        credentials: 'same-origin',
        headers: {
          'X-CSRF': '1',
          Accept: 'application/json',
        },
      });

      if (!response.ok) {
        return false;
      }

      const payload = (await response.json()) as BffSessionResponse;
      this.justLoggedOut.set(false);
      this.notice.set(null);
      this.applyBffPayload(payload);
      return true;
    } catch {
      this.state.update((s) => ({ ...s, kind: 'anonymous', bffUnavailable: true }));
      return false;
    }
  }

  async logout(): Promise<void> {
    if (this.isStandalone()) {
      this.notice.set('Running in offline standalone preview (no active BFF session).');
      return;
    }

    const fetchFn = this.view?.fetch?.bind(this.view);
    if (!fetchFn) return;

    try {
      const response = await fetchFn('/bff/logout', {
        method: 'POST',
        credentials: 'same-origin',
        headers: {
          'X-CSRF': '1',
          Accept: 'application/json',
        },
      });

      this.justLoggedOut.set(true);
      this.state.update((s) => ({
        ...INITIAL_STATE,
        guestPolicy: s.guestPolicy,
      }));

      if (response.ok) {
        const payload = (await response.json()) as BffLogoutResponse;
        if (payload.endSessionUrl) {
          this.view?.location.assign(payload.endSessionUrl);
        }
      }
    } catch {
      this.justLoggedOut.set(true);
      this.state.set(INITIAL_STATE);
    }
  }

  private async fetchSessionState(allowEagerGuest: boolean): Promise<void> {
    const fetchFn = this.view?.fetch?.bind(this.view);
    if (!fetchFn) {
      this.enterStandaloneIfLoopback();
      return;
    }

    try {
      const response = await fetchFn('/bff/session', {
        method: 'GET',
        credentials: 'same-origin',
        headers: {
          'X-CSRF': '1',
          Accept: 'application/json',
        },
      });

      const contentType = response.headers.get('content-type') ?? '';
      if (response.ok && contentType.includes('application/json')) {
        const payload = (await response.json()) as BffSessionResponse;
        this.applyBffPayload(payload);

        if (
          allowEagerGuest &&
          payload.kind === 'anonymous' &&
          payload.guestPolicy.enabled &&
          payload.guestPolicy.mode === 'eager' &&
          !this.justLoggedOut()
        ) {
          await this.startGuest();
        }
        return;
      }

      // Offline static harness (serveStatic on 127.0.0.1/localhost) returns 200 text/html.
      // Any non-loopback host or non-2xx status fails closed to anonymous.
      if (response.ok && contentType.includes('text/html') && this.isLoopbackHost()) {
        this.state.set({
          ...INITIAL_STATE,
          kind: 'standalone',
        });
        return;
      }

      this.state.set({
        ...INITIAL_STATE,
        kind: 'anonymous',
        bffUnavailable: true,
      });
    } catch {
      this.state.set({
        ...INITIAL_STATE,
        kind: 'anonymous',
        bffUnavailable: true,
      });
    }
  }

  private applyBffPayload(payload: BffSessionResponse): void {
    this.state.set({
      kind: payload.kind,
      publicSessionId: payload.publicSessionId,
      guestId: payload.guestId,
      user: payload.user,
      expiresAt: payload.expiresAt,
      guestPolicy: payload.guestPolicy ?? DEFAULT_GUEST_POLICY,
      loginUrl: payload.loginUrl || '/bff/login',
      guestUpgradeStatus: payload.guestUpgradeStatus ?? null,
      bffUnavailable: false,
    });
  }

  private enterStandaloneIfLoopback(): void {
    if (this.isLoopbackHost()) {
      this.state.set({ ...INITIAL_STATE, kind: 'standalone' });
    }
  }

  private isLoopbackHost(): boolean {
    const hostname = this.view?.location?.hostname ?? '';
    return hostname === '127.0.0.1' || hostname === 'localhost' || hostname === '::1';
  }

  private currentPath(): string {
    const loc = this.view?.location;
    if (!loc) return '/';
    return `${loc.pathname}${loc.search}`;
  }
}

export function normalizeLocalReturnUrl(value: string | null | undefined): string {
  if (!value) return '/';
  const trimmed = value.trim();
  if (!trimmed.startsWith('/') || trimmed.startsWith('//') || trimmed.startsWith('/\\')) {
    return '/';
  }
  return trimmed;
}
