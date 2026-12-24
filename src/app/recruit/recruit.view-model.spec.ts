import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { vi } from 'vitest';
import type { HeroFormModel } from '../hero/hero.schema';
import { RecruitViewModel } from './recruit.view-model';

const CANDIDATE: HeroFormModel = { name: 'Comet', alias: 'Streak', powerClass: 'Cosmic', power: 70, bio: '' };

describe('RecruitViewModel', () => {
  const navigate = vi.fn();
  let vm: RecruitViewModel;
  let http: HttpTestingController;

  beforeEach(() => {
    navigate.mockReset();
    TestBed.configureTestingModule({
      providers: [
        RecruitViewModel,
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: Router, useValue: { navigate } },
      ],
    });
    vm = TestBed.inject(RecruitViewModel);
    http = TestBed.inject(HttpTestingController);
  });

  it('a 401 on recruit sets an error message and does not navigate', async () => {
    const pending = vm.createHero(CANDIDATE);
    http.expectOne({ method: 'POST', url: '/api/heroes' }).flush(null, { status: 401, statusText: 'Unauthorized' });
    await pending;

    expect(vm.error()).toContain('Sign in');
    expect(vm.saving()).toBe(false);
    expect(navigate).not.toHaveBeenCalled();
  });

  it('navigates to the server record once the API has created it', async () => {
    const pending = vm.createHero(CANDIDATE);
    expect(vm.saving()).toBe(true);
    http
      .expectOne({ method: 'POST', url: '/api/heroes' })
      .flush({ ...CANDIDATE, id: '13', status: 'Active', clearanceTier: 'Tier4', missionsRun: 0, successRate: 0, threatsFaced: 0 });
    await pending;

    expect(vm.error()).toBeNull();
    expect(navigate).toHaveBeenCalledWith(['/detail', '13']);
  });

  it('ignores a second submit while the first is in flight', async () => {
    const first = vm.createHero(CANDIDATE);
    await vm.createHero(CANDIDATE);
    http.expectOne({ method: 'POST', url: '/api/heroes' }).flush(null, { status: 500, statusText: 'Server Error' });
    await first;
    expect(navigate).not.toHaveBeenCalled();
  });
});
