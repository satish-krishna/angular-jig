import { DOCUMENT } from '@angular/common';
import { Injectable, computed, inject, signal } from '@angular/core';
import { BFF_AUTH_CONFIG } from './bff-auth.config';
import type {
  AuthSessionState,
  BffLogoutResponse,
  BffSessionResponse,
  SessionItem,
  SessionItemDeleteResult,
  SessionItemWriteMode,
  SessionItemWriteResult,
} from './bff-auth.models';

const DEFAULT_GUEST_POLICY = {
  enabled: true,
  mode: 'lazy' as const,
  autoCreateOnApiWrite: true,
};

@Injectable({ providedIn: 'root' })
export class AuthSessionService {
  private readonly document = inject(DOCUMENT);
  private readonly config = inject(BFF_AUTH_CONFIG);
  private readonly view = this.document.defaultView;

  private readonly basePath = this.config.bffBasePath.replace(/\/+$/, '');
  private readonly initialState: AuthSessionState = {
    kind: 'anonymous',
    publicSessionId: null,
    guestId: null,
    user: null,
    expiresAt: null,
    guestPolicy: DEFAULT_GUEST_POLICY,
    loginUrl: `${this.basePath}/login`,
    guestUpgradeStatus: null,
    bffUnavailable: false,
  };

  private readonly state = signal<AuthSessionState>(this.initialState);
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
      return current.user?.name || current.user?.email || current.user?.subject || 'Signed-in User';
    }
    if (current.kind === 'guest') {
      return 'Guest Operator';
    }
    if (current.kind === 'standalone') {
      return this.config.standaloneDisplayName;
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
      return this.config.standaloneSubtext;
    }
    return current.bffUnavailable ? 'Auth service unavailable' : 'Not signed in';
  });

  readonly initials = computed(() => {
    const name = this.displayName().trim();
    if (!name) return 'U';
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
      this.notice.set('Running in offline standalone preview (start BFF host for OAuth PKCE login).');
      return;
    }

    const target = normalizeLocalReturnUrl(returnUrl ?? this.currentPath());
    const loginPath = `${this.state().loginUrl}?returnUrl=${encodeURIComponent(target)}`;
    this.view?.location.assign(loginPath);
  }

  async startGuest(): Promise<boolean> {
    if (this.isStandalone()) {
      this.notice.set('Guest sessions are managed by the BFF host when running with the backend.');
      return true;
    }

    const fetchFn = this.view?.fetch?.bind(this.view);
    if (!fetchFn) return false;

    try {
      const response = await fetchFn(`${this.basePath}/guest`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: {
          [this.config.csrfHeaderName]: this.config.csrfHeaderValue,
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
      const response = await fetchFn(`${this.basePath}/logout`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: {
          [this.config.csrfHeaderName]: this.config.csrfHeaderValue,
          Accept: 'application/json',
        },
      });

      this.justLoggedOut.set(true);
      this.state.update((s) => ({
        ...this.initialState,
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
      this.state.set(this.initialState);
    }
  }

  private async fetchSessionState(allowEagerGuest: boolean): Promise<void> {
    const fetchFn = this.view?.fetch?.bind(this.view);
    if (!fetchFn) {
      this.enterStandaloneIfAllowed();
      return;
    }

    try {
      const response = await fetchFn(`${this.basePath}/session`, {
        method: 'GET',
        credentials: 'same-origin',
        headers: {
          [this.config.csrfHeaderName]: this.config.csrfHeaderValue,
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

      if (
        response.ok &&
        contentType.includes('text/html') &&
        this.config.allowLoopbackStandalone &&
        this.isLoopbackHost()
      ) {
        this.state.set({
          ...this.initialState,
          kind: 'standalone',
        });
        return;
      }

      this.state.set({
        ...this.initialState,
        kind: 'anonymous',
        bffUnavailable: true,
      });
    } catch {
      this.state.set({
        ...this.initialState,
        kind: 'anonymous',
        bffUnavailable: true,
      });
    }
  }

  async setSessionItem(
    key: string,
    value: string,
    mode?: SessionItemWriteMode,
  ): Promise<SessionItemWriteResult> {
    if (!this.view?.fetch) {
      return { ok: false, status: 'error', error: 'fetch_unavailable' };
    }

    try {
      const response = await this.view.fetch(
        `${this.basePath}/session/items/${encodeURIComponent(key)}`,
        {
          method: 'PUT',
          credentials: 'same-origin',
          headers: {
            'Content-Type': 'application/json',
            Accept: 'application/json',
            [this.config.csrfHeaderName]: this.config.csrfHeaderValue,
          },
          body: JSON.stringify(mode ? { value, mode } : { value }),
        },
      );

      const contentType = response.headers.get('content-type') ?? '';
      const payload = contentType.includes('application/json')
        ? ((await response.json()) as Partial<SessionItem> & { error?: string })
        : {};

      if (response.status === 201) {
        return { ok: true, status: 'created', item: payload as SessionItem };
      }
      if (response.ok) {
        return { ok: true, status: 'updated', item: payload as SessionItem };
      }
      if (response.status === 409) {
        const status = payload.error === 'session_item_capacity_reached' ? 'capacity_reached' : 'already_set';
        return { ok: false, status, error: payload.error ?? 'session_item_write_once' };
      }
      if (response.status === 401) {
        return { ok: false, status: 'unauthorized', error: payload.error ?? 'session_required' };
      }
      if (response.status === 403) {
        return { ok: false, status: 'forbidden', error: payload.error ?? 'forbidden' };
      }
      if (response.status === 400) {
        return { ok: false, status: 'invalid', error: payload.error ?? 'invalid_request' };
      }
      return { ok: false, status: 'error', error: payload.error ?? 'unexpected_error' };
    } catch {
      return { ok: false, status: 'error', error: 'network_error' };
    }
  }

  async getSessionItem(key: string): Promise<SessionItem | null> {
    if (!this.view?.fetch) return null;

    try {
      const response = await this.view.fetch(
        `${this.basePath}/session/items/${encodeURIComponent(key)}`,
        {
          method: 'GET',
          credentials: 'same-origin',
          headers: {
            Accept: 'application/json',
            [this.config.csrfHeaderName]: this.config.csrfHeaderValue,
          },
        },
      );

      const contentType = response.headers.get('content-type') ?? '';
      if (response.ok && contentType.includes('application/json')) {
        return (await response.json()) as SessionItem;
      }
      return null;
    } catch {
      return null;
    }
  }

  async getSessionItems(): Promise<readonly SessionItem[]> {
    if (!this.view?.fetch) return [];

    try {
      const response = await this.view.fetch(`${this.basePath}/session/items`, {
        method: 'GET',
        credentials: 'same-origin',
        headers: {
          Accept: 'application/json',
          [this.config.csrfHeaderName]: this.config.csrfHeaderValue,
        },
      });

      const contentType = response.headers.get('content-type') ?? '';
      if (response.ok && contentType.includes('application/json')) {
        const payload = (await response.json()) as { items?: SessionItem[] };
        return payload.items ?? [];
      }
      return [];
    } catch {
      return [];
    }
  }

  async removeSessionItem(key: string): Promise<SessionItemDeleteResult> {
    if (!this.view?.fetch) {
      return { ok: false, status: 'error', error: 'fetch_unavailable' };
    }

    try {
      const response = await this.view.fetch(
        `${this.basePath}/session/items/${encodeURIComponent(key)}`,
        {
          method: 'DELETE',
          credentials: 'same-origin',
          headers: {
            Accept: 'application/json',
            [this.config.csrfHeaderName]: this.config.csrfHeaderValue,
          },
        },
      );

      if (response.status === 204 || response.ok) {
        return { ok: true, status: 'deleted' };
      }

      const contentType = response.headers.get('content-type') ?? '';
      const payload = contentType.includes('application/json')
        ? ((await response.json()) as { error?: string })
        : {};

      if (response.status === 404) {
        return { ok: false, status: 'not_found', error: payload.error ?? 'session_item_not_found' };
      }
      if (response.status === 409) {
        return { ok: false, status: 'immutable_write_once', error: payload.error ?? 'session_item_write_once' };
      }
      if (response.status === 401) {
        return { ok: false, status: 'unauthorized', error: payload.error ?? 'session_required' };
      }
      if (response.status === 403) {
        return { ok: false, status: 'forbidden', error: payload.error ?? 'forbidden' };
      }
      return { ok: false, status: 'error', error: payload.error ?? 'unexpected_error' };
    } catch {
      return { ok: false, status: 'error', error: 'network_error' };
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
      loginUrl: payload.loginUrl || `${this.basePath}/login`,
      guestUpgradeStatus: payload.guestUpgradeStatus ?? null,
      bffUnavailable: false,
    });
  }

  private enterStandaloneIfAllowed(): void {
    if (this.config.allowLoopbackStandalone && this.isLoopbackHost()) {
      this.state.set({ ...this.initialState, kind: 'standalone' });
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
  if (
    !trimmed.startsWith('/') ||
    trimmed.startsWith('//') ||
    trimmed.startsWith('/\\') ||
    trimmed.includes('\\') ||
    /%5c/i.test(trimmed) ||
    /%(0[0-9a-f]|1[0-9a-f]|7f)/i.test(trimmed)
  ) {
    return '/';
  }
  return trimmed;
}
