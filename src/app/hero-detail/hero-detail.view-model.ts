import { Injectable, computed, inject, linkedSignal, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router } from '@angular/router';
import { AuthSessionService } from '@angular-jig/bff-auth';
import { keepWhileLoading } from '../data/keep-while-loading';
import { describeWriteFailure } from '../data/write-error';
import { HeroService } from '../hero/hero.service';
import { MissionService } from '../mission/mission.service';
import type { HeroFormModel } from '../hero/hero.schema';

@Injectable()
export class HeroDetailViewModel {
  private readonly heroService = inject(HeroService);
  private readonly missionService = inject(MissionService);
  private readonly session = inject(AuthSessionService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);

  // toSignal, not route.snapshot and not a .subscribe: the router reuses this
  // component when only the id changes, so a snapshot read in ngOnInit would
  // show the first hero forever. Converting the observable at the edge is the
  // house rule and, here, also the fix.
  private readonly params = toSignal(this.route.paramMap);

  readonly heroId = computed(() => this.params()?.get('id') ?? null);
  readonly hero = computed(() => {
    const id = this.heroId();
    return id ? this.heroService.byId(id) : null;
  });

  readonly loading = this.heroService.loading;
  readonly loadError = this.heroService.error;

  /** Guests read; only a signed-in user sees the controls that write. The BFF and the API enforce it regardless. */
  readonly canWrite = computed(() => this.session.isAuthenticated());

  /** True while a save is in flight: a second save is ignored and the form disables its button. */
  readonly saving = signal(false);

  /** Why the last save or retire failed, or null. The editor stays open while it is set. */
  readonly saveError = signal<string | null>(null);

  // Reseeds whenever the hero changes, so navigating to another hero returns the
  // reader to Overview instead of stranding them in a stale editor. This is the
  // same reseeding behaviour the old edit-mode flag had, moved onto the tab key.
  readonly tab = linkedSignal(() => {
    this.heroId();
    return 'overview';
  });

  // The missions list reloads whenever a hero changes; keep it on screen meanwhile.
  private readonly allMissions = keepWhileLoading(this.missionService.missions, this.missionService.loading);

  /** Why the missions list failed to load, or null. Without it a failed load reads as "no missions". */
  readonly missionsError = this.missionService.error;

  readonly missions = computed(() => {
    const id = this.heroId();
    return id ? this.allMissions().filter((m) => m.heroIds.includes(id)) : [];
  });

  async saveHero(data: HeroFormModel): Promise<void> {
    const hero = this.hero();
    if (!hero || this.saving()) return;
    this.saving.set(true);
    this.saveError.set(null);
    try {
      await this.heroService.update(hero.id, data);
      this.tab.set('overview');
    } catch (error) {
      this.saveError.set(describeWriteFailure(error, 'Could not save the hero'));
    } finally {
      this.saving.set(false);
    }
  }

  cancelEdit() {
    this.saveError.set(null);
    this.tab.set('overview');
  }

  async retireHero(): Promise<void> {
    const hero = this.hero();
    if (!hero) return;
    this.saveError.set(null);
    try {
      await this.heroService.remove(hero.id);
    } catch (error) {
      this.saveError.set(describeWriteFailure(error, 'Could not retire the hero'));
      return;
    }
    await this.router.navigate(['/roster']);
  }
}
