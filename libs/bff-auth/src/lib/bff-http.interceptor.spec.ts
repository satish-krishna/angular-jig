import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { firstValueFrom } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { AuthSessionService, BFF_AUTH_CONFIG, DEFAULT_BFF_AUTH_CONFIG, bffHttpInterceptor } from '../index';

function setup() {
  const refreshSessionState = vi.fn().mockResolvedValue(true);
  TestBed.configureTestingModule({
    providers: [
      { provide: BFF_AUTH_CONFIG, useValue: DEFAULT_BFF_AUTH_CONFIG },
      { provide: AuthSessionService, useValue: { refreshSessionState } },
      provideHttpClient(withInterceptors([bffHttpInterceptor])),
      provideHttpClientTesting(),
    ],
  });

  return {
    http: TestBed.inject(HttpClient),
    backend: TestBed.inject(HttpTestingController),
    refreshSessionState,
  };
}

describe('@angular-jig/bff-auth bffHttpInterceptor', () => {
  it('re-reads session state when an API call returns 401', async () => {
    const { http, backend, refreshSessionState } = setup();

    const call = firstValueFrom(http.get('/api/ops/profile'));
    backend.expectOne('/api/ops/profile').flush({ error: 'session_expired' }, { status: 401, statusText: 'Unauthorized' });

    await expect(call).rejects.toMatchObject({ status: 401 });
    expect(refreshSessionState).toHaveBeenCalledTimes(1);
  });

  it('does not treat a 503 token_refresh_unavailable as a sign-out', async () => {
    const { http, backend, refreshSessionState } = setup();

    const call = firstValueFrom(http.get('/api/ops/profile'));
    backend
      .expectOne('/api/ops/profile')
      .flush({ error: 'token_refresh_unavailable' }, { status: 503, statusText: 'Service Unavailable' });

    await expect(call).rejects.toMatchObject({ status: 503 });
    expect(refreshSessionState).not.toHaveBeenCalled();
  });
});
