import { DOCUMENT } from '@angular/common';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import {
  AuthSessionService,
  normalizeLocalReturnUrl,
  type BffSessionResponse,
} from '../index';

function createMockDocument(hostname: string, fetchImpl: typeof fetch, assignSpy = vi.fn()) {
  return {
    defaultView: {
      fetch: fetchImpl,
      location: {
        hostname,
        pathname: '/overview',
        search: '',
        assign: assignSpy,
      },
    },
  };
}

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'content-type': 'application/json' },
  });
}

describe('@angular-jig/bff-auth AuthSessionService', () => {
  it('enters eager guest session automatically when BFF advertises eager mode', async () => {
    const anonymousPayload: BffSessionResponse = {
      kind: 'anonymous',
      publicSessionId: null,
      guestId: null,
      user: null,
      expiresAt: null,
      guestPolicy: { enabled: true, mode: 'eager', autoCreateOnApiWrite: true },
      loginUrl: '/bff/login',
    };
    const guestPayload: BffSessionResponse = {
      kind: 'guest',
      publicSessionId: 'pub-1',
      guestId: 'guest_abc123',
      user: null,
      expiresAt: '2026-12-18T00:00:00Z',
      guestPolicy: { enabled: true, mode: 'eager', autoCreateOnApiWrite: true },
      loginUrl: '/bff/login',
    };

    const fetchMock = vi.fn<typeof fetch>()
      .mockResolvedValueOnce(jsonResponse(anonymousPayload))
      .mockResolvedValueOnce(jsonResponse(guestPayload, 201));

    TestBed.configureTestingModule({
      providers: [{ provide: DOCUMENT, useValue: createMockDocument('app.example.com', fetchMock) }],
    });

    const service = TestBed.inject(AuthSessionService);
    await service.bootstrap();

    expect(service.kind()).toBe('guest');
    expect(service.guestId()).toBe('guest_abc123');
    expect(fetchMock).toHaveBeenCalledTimes(2);
    expect(fetchMock.mock.calls[0][0]).toBe('/bff/session');
    expect(fetchMock.mock.calls[1][0]).toBe('/bff/guest');
  });

  it('stays anonymous on bootstrap in lazy mode without minting a guest session', async () => {
    const anonymousPayload: BffSessionResponse = {
      kind: 'anonymous',
      publicSessionId: null,
      guestId: null,
      user: null,
      expiresAt: null,
      guestPolicy: { enabled: true, mode: 'lazy', autoCreateOnApiWrite: true },
      loginUrl: '/bff/login',
    };

    const fetchMock = vi.fn<typeof fetch>().mockResolvedValueOnce(jsonResponse(anonymousPayload));

    TestBed.configureTestingModule({
      providers: [{ provide: DOCUMENT, useValue: createMockDocument('app.example.com', fetchMock) }],
    });

    const service = TestBed.inject(AuthSessionService);
    await service.bootstrap();

    expect(service.kind()).toBe('anonymous');
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('on loopback with no BFF session the app is signed out', async () => {
    // A static server answers /bff/session with the SPA's index.html. There is no session to preview,
    // so the app is signed out and says the BFF is unavailable, on loopback exactly as anywhere else.
    const htmlFetch = vi.fn<typeof fetch>().mockImplementation(async () =>
      new Response('<html></html>', { status: 200, headers: { 'content-type': 'text/html' } }),
    );

    for (const hostname of ['127.0.0.1', 'localhost', 'prod.example.com']) {
      TestBed.resetTestingModule();
      TestBed.configureTestingModule({
        providers: [{ provide: DOCUMENT, useValue: createMockDocument(hostname, htmlFetch) }],
      });
      const service = TestBed.inject(AuthSessionService);
      await service.bootstrap();
      expect(service.isAuthenticated()).toBe(false);
      expect(service.isGuest()).toBe(false);
      expect(service.isAnonymous()).toBe(true);
      expect(service.bffUnavailable()).toBe(true);
    }
  });

  it('navigates to /bff/login with normalized local returnUrl and rejects encoded backslashes/control chars', () => {
    const assignSpy = vi.fn();
    const fetchMock = vi.fn<typeof fetch>();

    TestBed.configureTestingModule({
      providers: [{ provide: DOCUMENT, useValue: createMockDocument('app.example.com', fetchMock, assignSpy) }],
    });
    const service = TestBed.inject(AuthSessionService);
    service.login('/profile');
    expect(assignSpy).toHaveBeenCalledWith('/bff/login?returnUrl=%2Fprofile');

    expect(normalizeLocalReturnUrl('https://evil.example')).toBe('/');
    expect(normalizeLocalReturnUrl('//evil.example')).toBe('/');
    expect(normalizeLocalReturnUrl('/%5Cevil.example')).toBe('/');
    expect(normalizeLocalReturnUrl('/bad%0Aline')).toBe('/');
    expect(normalizeLocalReturnUrl('/reports?tab=1')).toBe('/reports?tab=1');
  });

  it('rejects returnUrl values with dot segments, which a browser resolves to a path starting with //', () => {
    for (const value of ['/.//evil.example', '/%2e//evil.example', '/..//evil.example', '/a/%2E%2E//evil.example', '/a/.']) {
      expect(normalizeLocalReturnUrl(value), value).toBe('/');
    }
    for (const value of ['/files/report.v2', '/.well-known/x', '/a/...', '/search?q=../x', '/page#./section']) {
      expect(normalizeLocalReturnUrl(value), value).toBe(value);
    }
  });

  it('stores, reads, and removes session key/value items using BFF-configured modes', async () => {
    const item = {
      key: 'tx.primary',
      value: 'order-100',
      mode: 'writeOnce' as const,
      createdAt: '2026-12-17T00:00:00Z',
      updatedAt: '2026-12-17T00:00:00Z',
    };

    const fetchMock = vi.fn<typeof fetch>()
      .mockResolvedValueOnce(jsonResponse(item, 201))
      .mockResolvedValueOnce(jsonResponse(item, 200))
      .mockResolvedValueOnce(jsonResponse({ error: 'session_item_write_once' }, 409))
      .mockResolvedValueOnce(jsonResponse({ error: 'session_item_key_not_allowed' }, 403))
      .mockResolvedValueOnce(jsonResponse({ items: [item] }, 200))
      .mockResolvedValueOnce(jsonResponse({ error: 'session_item_write_once' }, 409))
      .mockResolvedValueOnce(new Response(null, { status: 204 }));

    TestBed.configureTestingModule({
      providers: [{ provide: DOCUMENT, useValue: createMockDocument('app.example.com', fetchMock) }],
    });

    const service = TestBed.inject(AuthSessionService);

    const created = await service.setSessionItem('tx.primary', 'order-100');
    expect(created.ok).toBe(true);
    expect(created.status).toBe('created');
    expect(created.item?.mode).toBe('writeOnce');
    expect(fetchMock.mock.calls[0][1]?.body).toBe(JSON.stringify({ value: 'order-100' }));

    const loaded = await service.getSessionItem('tx.primary');
    expect(loaded?.value).toBe('order-100');

    const conflict = await service.setSessionItem('tx.primary', 'order-200');
    expect(conflict.ok).toBe(false);
    expect(conflict.status).toBe('already_set');

    const disallowed = await service.setSessionItem('server.secret', 'tamper');
    expect(disallowed.ok).toBe(false);
    expect(disallowed.status).toBe('forbidden');

    const all = await service.getSessionItems();
    expect(all).toHaveLength(1);

    const immutableDel = await service.removeSessionItem('tx.primary');
    expect(immutableDel.ok).toBe(false);
    expect(immutableDel.status).toBe('immutable_write_once');

    const mutableDel = await service.removeSessionItem('tx.active');
    expect(mutableDel.ok).toBe(true);
    expect(mutableDel.status).toBe('deleted');
  });
});
