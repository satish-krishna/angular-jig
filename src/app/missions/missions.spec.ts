import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { AuthSessionService } from '@angular-jig/bff-auth';
import type { Mission } from '../mission/mission.schema';
import { Missions } from './missions';
import { MissionsViewModel } from './missions.view-model';

const MISSIONS: Mission[] = [
  { id: '1', codename: 'Tidebreaker', objective: 'Halt the Leviathan Bloom', status: 'Active', priority: true, threatId: '1', heroIds: [], startedOn: '2026-08-02', debrief: '' },
];

describe('Missions screen wiring', () => {
  let authenticated: boolean;

  async function render() {
    await TestBed.configureTestingModule({
      imports: [Missions],
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: AuthSessionService, useValue: { isAuthenticated: () => authenticated } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(Missions);
    TestBed.tick();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/missions').flush(MISSIONS);
    http.expectOne('/api/threats').flush([]);
    await fixture.whenStable();
    return fixture;
  }

  beforeEach(() => {
    authenticated = true;
  });

  it('sets the mission being edited when the Edit control is activated', async () => {
    const fixture = await render();

    // The component provides its own ViewModel, so read the instance the
    // template is actually bound to rather than a fresh one.
    const vm = fixture.debugElement.injector.get(MissionsViewModel);

    expect(vm.editing()).toBeNull();

    const editControl = fixture.nativeElement.querySelector(
      '[data-testid="edit-mission"]',
    ) as HTMLElement | null;
    expect(editControl).toBeTruthy();

    editControl!.click();
    await fixture.whenStable();

    // Crosses the template-to-ViewModel seam: this fails if the click handler
    // is missing, which a direct vm.startEdit() call cannot detect.
    expect(vm.editing()).toBe('1');
    expect(vm.editingMission()?.id).toBe('1');
  });

  it('renders no write control for a guest', async () => {
    authenticated = false;
    const fixture = await render();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.textContent).toContain('Tidebreaker');
    expect(root.querySelector('[data-testid="edit-mission"]')).toBeNull();
    expect(root.querySelector('[data-testid="create-mission"]')).toBeNull();
    expect(root.querySelector('[aria-label^="Delete"]')).toBeNull();
  });
});
