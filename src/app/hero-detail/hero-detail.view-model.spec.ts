import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { AuthSessionService } from '@angular-jig/bff-auth';
import { of } from 'rxjs';
import { vi } from 'vitest';
import type { Hero } from '../hero/hero.schema';
import { MissionService } from '../mission/mission.service';
import { HeroDetailViewModel } from './hero-detail.view-model';

const HERO: Hero = {
  id: '1',
  name: 'Silverwing',
  alias: 'SWing',
  powerClass: 'Aerial',
  power: 92,
  status: 'Active',
  clearanceTier: 'Tier1',
  missionsRun: 47,
  successRate: 0.96,
  threatsFaced: 23,
  bio: 'Wind.',
};

describe('HeroDetailViewModel', () => {
  const navigate = vi.fn();
  let vm: HeroDetailViewModel;
  let http: HttpTestingController;

  beforeEach(async () => {
    navigate.mockReset();
    TestBed.configureTestingModule({
      providers: [
        HeroDetailViewModel,
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ id: '1' })) } },
        { provide: Router, useValue: { navigate } },
        { provide: AuthSessionService, useValue: { isAuthenticated: () => true } },
      ],
    });
    vm = TestBed.inject(HeroDetailViewModel);
    http = TestBed.inject(HttpTestingController);
    // Reading the hero starts the list request; answer it, and the missions list the screen also reads.
    vm.hero();
    vm.missions();
    TestBed.tick();
    http.expectOne('/api/heroes').flush([HERO]);
    http.expectOne('/api/missions').flush([]);
    await Promise.resolve();
    TestBed.tick();
  });

  it("save awaits the API and shows the server's record", async () => {
    vm.tab.set('edit');
    const pending = vm.saveHero({ name: 'Silverwing II', alias: 'SWing', powerClass: 'Aerial', power: 92, bio: 'Wind.' });

    // Nothing is claimed saved before the server answers.
    expect(vm.saving()).toBe(true);
    expect(vm.tab()).toBe('edit');
    expect(vm.hero()?.name).toBe('Silverwing');

    // The server owns the record: it answers with its own spelling, not the one the form sent.
    http.expectOne({ method: 'PUT', url: '/api/heroes/1' }).flush({ ...HERO, name: 'Silverwing (server)' });
    await pending;

    expect(vm.hero()?.name).toBe('Silverwing (server)');
    expect(vm.tab()).toBe('overview');
    expect(vm.saving()).toBe(false);
    expect(vm.saveError()).toBeNull();
  });

  it('keeps the editor open and says why when the API refuses the save', async () => {
    vm.tab.set('edit');
    const pending = vm.saveHero({ name: 'X', alias: 'Y', powerClass: 'Aerial', power: 1, bio: '' });
    http.expectOne({ method: 'PUT', url: '/api/heroes/1' }).flush(null, { status: 403, statusText: 'Forbidden' });
    await pending;

    expect(vm.tab()).toBe('edit');
    expect(vm.saveError()).not.toBeNull();
    expect(vm.hero()?.name).toBe('Silverwing');
  });

  it('exposes why the missions list failed to load, so the Missions tab does not call it empty', async () => {
    expect(vm.missionsError()).toBeNull();

    TestBed.inject(MissionService).reload();
    TestBed.tick();
    http.expectOne('/api/missions').flush(null, { status: 503, statusText: 'Service Unavailable' });
    await Promise.resolve();
    TestBed.tick();

    expect(vm.missionsError()).toBe('Could not load missions (503).');
  });

  it('retires through the API and leaves the screen only after it succeeds', async () => {
    const pending = vm.retireHero();
    expect(navigate).not.toHaveBeenCalled();
    http.expectOne({ method: 'DELETE', url: '/api/heroes/1' }).flush(null, { status: 204, statusText: 'No Content' });
    await pending;
    expect(navigate).toHaveBeenCalledWith(['/roster']);
  });
});
