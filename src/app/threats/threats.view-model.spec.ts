import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { AuthSessionService } from '@angular-jig/bff-auth';
import { vi } from 'vitest';
import type { Mission } from '../mission/mission.schema';
import type { Threat, ThreatFormModel } from '../threat/threat.schema';
import { ThreatsViewModel } from './threats.view-model';

const THREATS: Threat[] = [
  { id: '1', designation: 'Leviathan Bloom', category: 'Kaiju', level: 'Critical', status: 'Active', location: 'Sea of Japan', firstSeenOn: '2026-03-14', notes: '' },
  { id: '2', designation: 'The Gilded Hand', category: 'Syndicate', level: 'Severe', status: 'Contained', location: 'Zurich', firstSeenOn: '2025-11-02', notes: '' },
];
const MISSIONS: Mission[] = [
  { id: '1', codename: 'Tidebreaker', objective: 'Halt', status: 'Active', priority: true, threatId: '1', heroIds: [], startedOn: '2026-08-02', debrief: '' },
];
const FORM: ThreatFormModel = {
  designation: 'Pale Circuit',
  category: 'Rogue',
  level: 'Moderate',
  status: 'Active',
  location: 'Osaka',
  firstSeenOn: '2026-09-05',
  notes: '',
};

describe('ThreatsViewModel', () => {
  let vm: ThreatsViewModel;
  let http: HttpTestingController;
  const dialog = { close: vi.fn() };

  beforeEach(() => {
    dialog.close.mockReset();
    TestBed.configureTestingModule({
      providers: [
        ThreatsViewModel,
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: AuthSessionService, useValue: { isAuthenticated: () => true } },
      ],
    });
    vm = TestBed.inject(ThreatsViewModel);
    http = TestBed.inject(HttpTestingController);
    vm.filtered();
    vm.missionCount('1');
    TestBed.tick();
    http.expectOne('/api/threats').flush(THREATS);
    http.expectOne('/api/missions').flush(MISSIONS);
    TestBed.tick();
  });

  it('lists every threat by default', () => {
    expect(vm.filtered().map((t) => t.id)).toEqual(['1', '2']);
  });

  it('filters by designation', () => {
    vm.searchQuery.set('gilded');
    expect(vm.filtered().map((t) => t.id)).toEqual(['2']);
  });

  it('filters by level', () => {
    vm.levelFilter.set('Critical');
    expect(vm.filtered().map((t) => t.id)).toEqual(['1']);
  });

  it('filters by status', () => {
    vm.statusFilter.set('Contained');
    expect(vm.filtered().map((t) => t.id)).toEqual(['2']);
  });

  it('counts the missions linked to a threat', () => {
    expect(vm.missionCount('1')).toBe(1);
    expect(vm.missionCount('2')).toBe(0);
  });

  it('creates a threat through the API and closes the dialog once the server answers', async () => {
    vm.startCreate();
    const pending = vm.save(FORM, dialog);
    expect(dialog.close).not.toHaveBeenCalled();
    http.expectOne({ method: 'POST', url: '/api/threats' }).flush({ ...FORM, id: '3' });
    await pending;

    expect(vm.threats().map((t) => t.id)).toContain('3');
    expect(dialog.close).toHaveBeenCalledTimes(1);
  });

  it('keeps the dialog open and says why when the API refuses the save', async () => {
    vm.startCreate();
    const pending = vm.save(FORM, dialog);
    http.expectOne({ method: 'POST', url: '/api/threats' }).flush(null, { status: 422, statusText: 'Unprocessable' });
    await pending;

    expect(vm.saveError()).toContain('rejected');
    expect(dialog.close).not.toHaveBeenCalled();
  });

  it('removes a threat through the API', async () => {
    const pending = vm.remove('2');
    http.expectOne({ method: 'DELETE', url: '/api/threats/2' }).flush(null, { status: 204, statusText: 'No Content' });
    await pending;
    expect(vm.threats().map((t) => t.id)).toEqual(['1']);
  });
});
