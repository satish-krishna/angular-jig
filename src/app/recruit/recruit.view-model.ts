import { Injectable, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { describeWriteFailure } from '../data/write-error';
import { HeroService } from '../hero/hero.service';
import type { HeroFormModel } from '../hero/hero.schema';

@Injectable()
export class RecruitViewModel {
  private readonly heroService = inject(HeroService);
  private readonly router = inject(Router);

  // A stable value, not a factory: a function called from a template binding hands
  // the form a new object on every change detection pass, which reseeds it mid-typing.
  readonly newHeroTemplate: HeroFormModel = {
    name: '',
    alias: '',
    powerClass: 'Aerial',
    power: 50,
    bio: '',
  };

  /** True while the create request is in flight: a second submit is ignored and the form disables its button. */
  readonly saving = signal(false);

  /** Why the last recruit failed, or null. The screen stays put while it is set. */
  readonly error = signal<string | null>(null);

  async createHero(data: HeroFormModel): Promise<void> {
    if (this.saving()) return;
    this.saving.set(true);
    this.error.set(null);
    try {
      const hero = await this.heroService.create(data);
      await this.router.navigate(['/detail', hero.id]);
    } catch (error) {
      this.error.set(describeWriteFailure(error, 'Could not recruit the hero'));
    } finally {
      this.saving.set(false);
    }
  }

  cancel() {
    this.router.navigate(['/roster']);
  }
}
