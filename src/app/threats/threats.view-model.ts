import { Injectable, computed, inject, signal } from '@angular/core';
import { AuthSessionService } from '@angular-jig/bff-auth';
import { keepWhileLoading } from '../data/keep-while-loading';
import { describeWriteFailure } from '../data/write-error';
import { MissionService } from '../mission/mission.service';
import { ThreatService } from '../threat/threat.service';
import type { ThreatFormModel, ThreatLevel, ThreatStatus } from '../threat/threat.schema';

@Injectable()
export class ThreatsViewModel {
  private readonly threatService = inject(ThreatService);
  private readonly missionService = inject(MissionService);
  private readonly session = inject(AuthSessionService);

  // The missions list reloads when a threat changes; keep the counts steady meanwhile.
  private readonly missions = keepWhileLoading(this.missionService.missions, this.missionService.loading);

  readonly threats = this.threatService.threats;
  readonly loading = this.threatService.loading;
  readonly loadError = this.threatService.error;

  /** Why the missions list failed to load, or null. Without it the Missions column reads 0 for every threat. */
  readonly missionsError = this.missionService.error;

  /** Guests read; only a signed-in user sees the controls that write. The BFF and the API enforce it regardless. */
  readonly canWrite = computed(() => this.session.isAuthenticated());
  readonly columnCount = computed(() => 6 + (this.canWrite() ? 1 : 0));

  /** True while a save is in flight: a second save is ignored and the form disables its submit. */
  readonly saving = signal(false);

  /** Why the last save failed, or null. The dialog stays open while it is set. */
  readonly saveError = signal<string | null>(null);

  /** Why the last delete failed, or null. */
  readonly removeError = signal<string | null>(null);

  readonly searchQuery = signal('');
  readonly levelFilter = signal<ThreatLevel | 'all'>('all');
  readonly statusFilter = signal<ThreatStatus | 'all'>('all');

  /** The id of the threat being edited, '' for a new one, or null when closed. */
  readonly editing = signal<string | null>(null);

  readonly filtered = computed(() => {
    const q = this.searchQuery().toLowerCase();
    const level = this.levelFilter();
    const status = this.statusFilter();
    return this.threats()
      .filter((t) => level === 'all' || t.level === level)
      .filter((t) => status === 'all' || t.status === status)
      .filter((t) => !q || t.designation.toLowerCase().includes(q) || t.location.toLowerCase().includes(q));
  });

  readonly editingThreat = computed(() => {
    const id = this.editing();
    return id ? this.threatService.byId(id) : undefined;
  });

  missionCount(threatId: string): number {
    return this.missions().filter((m) => m.threatId === threatId).length;
  }

  startCreate(): void {
    this.saveError.set(null);
    this.editing.set('');
  }

  startEdit(id: string): void {
    this.saveError.set(null);
    this.editing.set(id);
  }

  cancel(): void {
    this.saveError.set(null);
    this.editing.set(null);
  }

  reload(): void {
    this.threatService.reload();
  }

  /** Saves, then closes the dialog it came from. A refused save sets saveError and leaves the dialog open. */
  async save(model: ThreatFormModel, dialog: { close(): void }): Promise<void> {
    const id = this.editing();
    if (this.saving()) return;
    this.saving.set(true);
    this.saveError.set(null);
    try {
      if (id) {
        await this.threatService.update(id, model);
      } else {
        await this.threatService.create(model);
      }
    } catch (error) {
      this.saveError.set(describeWriteFailure(error, 'Could not save the threat'));
      return;
    } finally {
      this.saving.set(false);
    }
    this.editing.set(null);
    dialog.close();
  }

  async remove(id: string): Promise<void> {
    this.removeError.set(null);
    try {
      await this.threatService.remove(id);
    } catch (error) {
      this.removeError.set(describeWriteFailure(error, 'Could not delete the threat'));
      return;
    }
    if (this.editing() === id) this.editing.set(null);
  }
}
