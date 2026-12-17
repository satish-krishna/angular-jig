import { DOCUMENT } from '@angular/common';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { AuthSessionService, normalizeLocalReturnUrl } from './auth-session.service';
import type { BffSessionResponse } from './auth-session.models';

function createMockDocument(hostname: string, fetchImpl: typeof fetch, assignSpy = vi.fn()) {
  return {
    defaultView: {
      fetch: fetchImpl,
      location: {
        hostname,
        pathname: '/dashboard',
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

describe('AuthSessionService', () => {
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

  it('enters standalone mode on loopback HTML fallback, but fails closed on non-loopback hosts', async () => {
    const htmlFetch = vi.fn<typeof fetch>().mockResolvedValue(
      new Response('<html></html>', { status: 200, headers: { 'content-type': 'text/html' } }),
    );

    TestBed.configureTestingModule({
      providers: [{ provide: DOCUMENT, useValue: createMockDocument('127.0.0.1', htmlFetch) }],
    });
    const localService = TestBed.inject(AuthSessionService);
    await localService.bootstrap();
    expect(localService.isStandalone()).toBe(true);

    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [{ provide: DOCUMENT, useValue: createMockDocument('prod.heroops.example', htmlFetch) }],
    });
    const prodService = TestBed.inject(AuthSessionService);
    await prodService.bootstrap();
    expect(prodService.isStandalone()).toBe(false);
    expect(prodService.isAnonymous()).toBe(true);
    expect(prodService.bffUnavailable()).toBe(true);
  });

  it('navigates to /bff/login with normalized local returnUrl', () => {
    const assignSpy = vi.fn();
    const fetchMock = vi.fn<typeof fetch>();

    TestBed.configureTestingModule({
      providers: [{ provide: DOCUMENT, useValue: createMockDocument('app.example.com', fetchMock, assignSpy) }],
    });
    const service = TestBed.inject(AuthSessionService);
    service.login('/recruit');
    expect(assignSpy).toHaveBeenCalledWith('/bff/login?returnUrl=%2Frecruit');

    expect(normalizeLocalReturnUrl('https://evil.example')).toBe('/');
    expect(normalizeLocalReturnUrl('//evil.example')).toBe('/');
    expect(normalizeLocalReturnUrl('/missions?tab=1')).toBe('/missions?tab=1');
  });
});
