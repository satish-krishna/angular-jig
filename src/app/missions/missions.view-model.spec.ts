import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ApplicationRef } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { AuthSessionService } from '@angular-jig/bff-auth';
import { vi } from 'vitest';
import type { Mission, MissionFormModel } from '../mission/mission.schema';
import { ThreatService } from '../threat/threat.service';
import type { Threat } from '../threat/threat.schema';
import { MissionsViewModel } from './missions.view-model';

const MISSIONS: Mission[] = [
  { id: '1', codename: 'Tidebreaker', objective: 'Halt the Leviathan Bloom', status: 'Active', priority: true, threatId: '1', heroIds: ['1', '3'], startedOn: '2026-08-02', debrief: '' },
  { id: '2', codename: 'Cold Ledger', objective: 'Trace Gilded Hand financing', status: 'Active', priority: false, threatId: '2', heroIds: ['6'], startedOn: '2026-07-19', debrief: '' },
];
const THREATS: Threat[] = [
  { id: '1', designation: 'Leviathan Bloom', category: 'Kaiju', level: 'Critical', status: 'Active', location: 'Sea of Japan', firstSeenOn: '2026-03-14', notes: '' },
];
const FORM: MissionFormModel = {
  codename: 'Deep Quiet',
  objective: 'Survey the shelf',
  status: 'Planned',
  priority: false,
  threatId: null,
  startedOn: '2026-09-07',
  debrief: '',
};

describe('MissionsViewModel', () => {
  let vm: MissionsViewModel;
  let http: HttpTestingController;
  let authenticated: boolean;
  const dialog = { close: vi.fn() };

  beforeEach(() => {
    authenticated = true;
    dialog.close.mockReset();
    TestBed.configureTestingModule({
      providers: [
        MissionsViewModel,
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: AuthSessionService, useValue: { isAuthenticated: () => authenticated } },
      ],
    });
    vm = TestBed.inject(MissionsViewModel);
    http = TestBed.inject(HttpTestingController);
    // Reading the lists starts their requests.
    vm.filtered();
    vm.threatIdOptions();
    TestBed.tick();
    http.expectOne('/api/missions').flush(MISSIONS);
    http.expectOne('/api/threats').flush(THREATS);
    TestBed.tick();
  });

  it('lists every mission by default', () => {
    expect(vm.filtered().map((m) => m.id)).toEqual(['1', '2']);
  });

  it('filters by codename', () => {
    vm.searchQuery.set('cold');
    expect(vm.filtered().map((m) => m.id)).toEqual(['2']);
  });

  it('filters to priority missions only', () => {
    vm.priorityOnly.set(true);
    expect(vm.filtered().map((m) => m.id)).toEqual(['1']);
  });

  it('offers the threats as options for the linked threat', () => {
    expect(vm.threatIdOptions()).toEqual([{ value: '1', label: 'Leviathan Bloom' }]);
    expect(vm.optionsError()).toBeNull();
  });

  it('says the threat choices are missing, rather than offering none, when the threat list fails to load', async () => {
    TestBed.inject(ThreatService).reload();
    TestBed.tick();
    http.expectOne('/api/threats').flush('down', { status: 503, statusText: 'Service Unavailable' });
    TestBed.tick();
    await TestBed.inject(ApplicationRef).whenStable();
    expect(vm.optionsError()).toBe('Could not load the threats to choose from. Try again later.');
    expect(vm.threatIdOptions()).toEqual([]);
  });

  it('shows write controls only to a signed-in user', () => {
    expect(vm.canWrite()).toBe(true);
    authenticated = false;
    const guestVm = TestBed.runInInjectionContext(() => new MissionsViewModel());
    expect(guestVm.canWrite()).toBe(false);
  });

  it('creates a mission through the API and closes the dialog once the server answers', async () => {
    vm.startCreate();
    const pending = vm.save(FORM, dialog);
    expect(vm.saving()).toBe(true);
    expect(dialog.close).not.toHaveBeenCalled();

    http.expectOne({ method: 'POST', url: '/api/missions' }).flush({ ...FORM, id: '3', heroIds: [] });
    await pending;

    expect(vm.missions().map((m) => m.id)).toContain('3');
    expect(dialog.close).toHaveBeenCalledTimes(1);
    expect(vm.editing()).toBeNull();
    expect(vm.saving()).toBe(false);
  });

  it('updates rather than creates when a mission is being edited', async () => {
    vm.startEdit('1');
    expect(vm.editingMission()?.id).toBe('1');
    const pending = vm.save({ ...FORM, codename: 'Renamed' }, dialog);

    http.expectOne({ method: 'PUT', url: '/api/missions/1' }).flush({ ...MISSIONS[0], codename: 'Renamed' });
    await pending;

    expect(vm.missions().find((m) => m.id === '1')?.codename).toBe('Renamed');
    expect(vm.missions()).toHaveLength(2);
    expect(vm.editing()).toBeNull();
  });

  it('keeps the dialog open and says why when the API refuses the save', async () => {
    vm.startCreate();
    const pending = vm.save(FORM, dialog);
    http.expectOne({ method: 'POST', url: '/api/missions' }).flush(null, { status: 401, statusText: 'Unauthorized' });
    await pending;

    expect(vm.saveError()).toBe('Sign in to make changes.');
    expect(dialog.close).not.toHaveBeenCalled();
    expect(vm.editing()).toBe('');
    expect(vm.saving()).toBe(false);
  });

  it('removes a mission through the API and reports a refusal', async () => {
    const pending = vm.remove('2');
    http.expectOne({ method: 'DELETE', url: '/api/missions/2' }).flush(null, { status: 204, statusText: 'No Content' });
    await pending;
    TestBed.tick();
    http.expectOne('/api/missions').flush([MISSIONS[0]]);
    expect(vm.missions().map((m) => m.id)).toEqual(['1']);

    const refused = vm.remove('1');
    http.expectOne({ method: 'DELETE', url: '/api/missions/1' }).flush(null, { status: 403, statusText: 'Forbidden' });
    await refused;
    expect(vm.removeError()).toContain('permission');
  });
});
