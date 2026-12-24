import { Injectable, computed, inject } from '@angular/core';
import { PreferencesService, type ThemeChoice } from '../preferences/preferences.service';

@Injectable()
export class SettingsViewModel {
  private readonly preferences = inject(PreferencesService);

  readonly theme = computed(() => this.preferences.theme());
  readonly compactTables = computed(() => this.preferences.compactTables());

  readonly themeOptions: ReadonlyArray<{ value: ThemeChoice; label: string }> = [
    { value: 'light', label: 'Light' },
    { value: 'dark', label: 'Dark' },
    { value: 'system', label: 'Follow system' },
  ];

  setTheme(theme: ThemeChoice): void {
    this.preferences.setTheme(theme);
  }

  setCompactTables(compact: boolean): void {
    this.preferences.setCompactTables(compact);
  }
}
