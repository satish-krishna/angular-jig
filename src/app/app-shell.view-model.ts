import { DOCUMENT } from '@angular/common';
import { Injectable, computed, effect, inject } from '@angular/core';
import { AuthSessionService } from './auth/auth-session.service';
import { PreferencesService } from './preferences/preferences.service';

@Injectable()
export class AppShellViewModel {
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
