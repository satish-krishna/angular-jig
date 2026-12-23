import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { AuthSessionService } from '@angular-jig/bff-auth';
import type { Threat } from '../threat/threat.schema';
import { Threats } from './threats';
import { ThreatsViewModel } from './threats.view-model';

const THREATS: Threat[] = [
  { id: '1', designation: 'Leviathan Bloom', category: 'Kaiju', level: 'Critical', status: 'Active', location: 'Sea of Japan', firstSeenOn: '2026-03-14', notes: '' },
];

describe('Threats screen wiring', () => {
  let authenticated: boolean;

  async function render() {
    await TestBed.configureTestingModule({
      imports: [Threats],
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: AuthSessionService, useValue: { isAuthenticated: () => authenticated } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(Threats);
    TestBed.tick();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/threats').flush(THREATS);
    http.expectOne('/api/missions').flush([]);
    await fixture.whenStable();
    return fixture;
  }

  beforeEach(() => {
    authenticated = true;
  });

  it('sets the threat being edited when the Edit control is activated', async () => {
    const fixture = await render();

    // Read the ViewModel out of the COMPONENT's injector, never via
    // TestBed.inject: the component provides its own, and a TestBed-level
    // instance would be a different object from the one the template binds to,
    // making the assertion prove nothing.
    const vm = fixture.debugElement.injector.get(ThreatsViewModel);

    expect(vm.editing()).toBeNull();

    const editControl = fixture.nativeElement.querySelector(
      '[data-testid="edit-threat"]',
    ) as HTMLElement | null;
    expect(editControl).toBeTruthy();

    editControl!.click();
    await fixture.whenStable();

    expect(vm.editing()).toBe('1');
    expect(vm.editingThreat()?.id).toBe('1');
  });

  it('clears a stale editing target when the create control is activated', async () => {
    const fixture = await render();

    const vm = fixture.debugElement.injector.get(ThreatsViewModel);

    // Simulate an Edit dialog that was opened and then dismissed without Cancel.
    vm.startEdit('1');
    expect(vm.editing()).toBe('1');
    await fixture.whenStable();

    const createControl = fixture.nativeElement.querySelector(
      '[data-testid="create-threat"]',
    ) as HTMLElement | null;
    expect(createControl).toBeTruthy();

    createControl!.click();
    await fixture.whenStable();

    // Without this reset, the next save would update the stale threat instead
    // of creating a new one.
    expect(vm.editing()).toBe('');
    expect(vm.editingThreat()).toBeUndefined();
  });

  it('renders no write control for a guest', async () => {
    authenticated = false;
    const fixture = await render();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.textContent).toContain('Leviathan Bloom');
    expect(root.querySelector('[data-testid="edit-threat"]')).toBeNull();
    expect(root.querySelector('[data-testid="create-threat"]')).toBeNull();
    expect(root.querySelector('[aria-label^="Delete"]')).toBeNull();
  });
});
