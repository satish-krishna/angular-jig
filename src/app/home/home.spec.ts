import { TestBed } from '@angular/core/testing';
import { APP_NAME } from '../app-name';
import { Home } from './home';

describe('Home', () => {
  it('shows the application name as its heading', async () => {
    await TestBed.configureTestingModule({ imports: [Home] }).compileComponents();
    const fixture = TestBed.createComponent(Home);
    await fixture.whenStable();
    expect(fixture.nativeElement.querySelector('h1')?.textContent).toContain(APP_NAME);
  });
});
