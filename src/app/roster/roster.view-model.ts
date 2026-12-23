import { Injectable, computed, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { AuthSessionService } from '@angular-jig/bff-auth';
import { describeWriteFailure } from '../data/write-error';
import { HeroService } from '../hero/hero.service';
import type { HeroStatus } from '../hero/hero.schema';

export type RosterSort = 'power' | 'name' | 'status';
export type RosterStatusFilter = HeroStatus | 'all';

@Injectable()
export class RosterViewModel {
  private readonly heroService = inject(HeroService);
  private readonly router = inject(Router);
  private readonly session = inject(AuthSessionService);

  readonly heroes = this.heroService.heroes;
  readonly loading = this.heroService.loading;
  readonly loadError = this.heroService.error;

  /** Guests read; only a signed-in user sees the controls that write. The BFF and the API enforce it regardless. */
  readonly canWrite = computed(() => this.session.isAuthenticated());
  readonly columnCount = computed(() => 5 + (this.canWrite() ? 1 : 0));

  /** Why the last retire failed, or null. */
  readonly retireError = signal<string | null>(null);

  readonly searchQuery = signal('');
  readonly statusFilter = signal<RosterStatusFilter>('all');
  readonly rosterSort = signal<RosterSort>('power');

  readonly sortOptions: ReadonlyArray<{ value: RosterSort; label: string }> = [
    { value: 'power', label: 'Power index' },
    { value: 'name', label: 'Name' },
    { value: 'status', label: 'Status' },
  ];

  readonly statusOptions: ReadonlyArray<{ value: RosterStatusFilter; label: string }> = [
    { value: 'all', label: 'All statuses' },
    { value: 'Active', label: 'Active' },
    { value: 'Injured', label: 'Injured' },
    { value: 'Reserve', label: 'Reserve' },
    { value: 'MIA', label: 'MIA' },
  ];

  readonly filtered = computed(() => {
    const q = this.searchQuery().toLowerCase();
    const status = this.statusFilter();
    const sort = this.rosterSort();
    return this.heroes()
      .filter((h) => status === 'all' || h.status === status)
      .filter((h) => !q || h.name.toLowerCase().includes(q) || h.alias.toLowerCase().includes(q))
      .sort((a, b) =>
        sort === 'name' ? a.name.localeCompare(b.name)
        : sort === 'status' ? a.status.localeCompare(b.status)
        : b.power - a.power,
      );
  });

  readonly sortLabel = computed(
    () => this.sortOptions.find((option) => option.value === this.rosterSort())?.label ?? '',
  );

  readonly sortToString = (value: string) =>
    this.sortOptions.find((option) => option.value === value)?.label ?? '';

  readonly statusToString = (value: string) =>
    this.statusOptions.find((option) => option.value === value)?.label ?? '';

  editHero(id: string) {
    this.router.navigate(['/detail', id]);
  }

  reload(): void {
    this.heroService.reload();
  }

  async retireHero(id: string): Promise<void> {
    this.retireError.set(null);
    try {
      await this.heroService.remove(id);
    } catch (error) {
      this.retireError.set(describeWriteFailure(error, 'Could not retire the hero'));
    }
  }
}
