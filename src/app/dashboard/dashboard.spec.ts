import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Dashboard } from './dashboard';

describe('Dashboard links', () => {
  async function render() {
    const fixture = TestBed.createComponent(Dashboard);
    TestBed.tick();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/heroes').flush([]);
    http.expectOne('/api/missions').flush([]);
    http.expectOne('/api/threats').flush([]);
    await fixture.whenStable();
    return fixture;
  }

  beforeEach(async () => {
    localStorage.clear();
    await TestBed.configureTestingModule({
      imports: [Dashboard],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
  });

  it('renders the Recruit button as a link to /recruit', async () => {
    const fixture = await render();

    const links = Array.from(
      fixture.nativeElement.querySelectorAll('a') as NodeListOf<HTMLAnchorElement>,
    );
    const recruit = links.find((a) => a.textContent?.includes('Recruit'));
    expect(recruit).toBeTruthy();
    expect(recruit!.getAttribute('href')).toBe('/recruit');
  });

  it('renders the "View all roster" link to /roster', async () => {
    const fixture = await render();

    const links = Array.from(
      fixture.nativeElement.querySelectorAll('a') as NodeListOf<HTMLAnchorElement>,
    );
    const viewAll = links.find((a) => a.textContent?.includes('View all roster'));
    expect(viewAll).toBeTruthy();
    expect(viewAll!.getAttribute('href')).toBe('/roster');
  });
});
