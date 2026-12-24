import { DOCUMENT } from '@angular/common';
import { Injectable, computed, effect, inject } from '@angular/core';
import { AuthSessionService } from '@angular-jig/bff-auth';
import { APP_NAME } from './app-name';
import { PreferencesService } from './preferences/preferences.service';

export interface NavItem {
  readonly route: string;
  readonly label: string;
  readonly icon: string;
  /** Match the route exactly, so a parent path does not keep its entry highlighted on a child. */
  readonly exact: boolean;
}

@Injectable()
export class AppShellViewModel {
  readonly appName = APP_NAME;

  /** One entry per line, so a sample's entries can be removed by route. */
  readonly navItems: readonly NavItem[] = [
    { route: '/home', label: 'Home', icon: 'lucideHouse', exact: true },
    { route: '/dashboard', label: 'Dashboard', icon: 'lucideLayoutDashboard', exact: true },
    { route: '/roster', label: 'Roster', icon: 'lucideUsers', exact: true },
    { route: '/missions', label: 'Missions', icon: 'lucideTarget', exact: false },
    { route: '/threats', label: 'Threats', icon: 'lucideShieldAlert', exact: false },
    { route: '/recruit', label: 'Recruit', icon: 'lucideUserPlus', exact: false },
    { route: '/settings', label: 'Settings', icon: 'lucideSettings', exact: false },
  ];

  private readonly document = inject(DOCUMENT);
  private readonly preferences = inject(PreferencesService);
  private readonly auth = inject(AuthSessionService);

  readonly isDark = computed(() => this.preferences.isDark());
  readonly theme = computed(() => this.preferences.theme());
  readonly isAuthenticated = computed(() => this.auth.isAuthenticated());
  readonly userDisplayName = computed(() => this.auth.displayName());
  readonly userSubtext = computed(() => this.auth.displaySubtext());
  readonly userInitials = computed(() => this.auth.initials());

  constructor() {
    effect(() => {
      this.document.documentElement.classList.toggle('dark', this.isDark());
    });
  }

  toggleTheme(): void {
    this.preferences.setTheme(this.preferences.isDark() ? 'light' : 'dark');
  }

  signIn(): void {
    this.auth.login();
  }

  signOut(): void {
    void this.auth.logout();
  }
}
