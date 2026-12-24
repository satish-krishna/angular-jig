import { Injectable, computed, inject, signal } from '@angular/core';
import { AuthSessionService } from '@angular-jig/bff-auth';
import { keepWhileLoading } from '../data/keep-while-loading';
import { describeWriteFailure } from '../data/write-error';
import { MissionService } from '../mission/mission.service';
import { ThreatService } from '../threat/threat.service';
import type { MissionFormModel } from '../mission/mission.schema';

@Injectable()
export class MissionsViewModel {
  private readonly missionService = inject(MissionService);
  private readonly threatService = inject(ThreatService);
  private readonly session = inject(AuthSessionService);

  readonly loading = this.missionService.loading;
  // The list reloads when a threat or hero changes; keep it on screen meanwhile instead of flashing the empty state.
  readonly missions = keepWhileLoading(this.missionService.missions, this.missionService.loading);
  readonly loadError = this.missionService.error;

  /** Guests read; only a signed-in user sees the controls that write. The BFF and the API enforce it regardless. */
  readonly canWrite = computed(() => this.session.isAuthenticated());
  readonly columnCount = computed(() => 5 + (this.canWrite() ? 1 : 0));

  /** True while a save is in flight: a second save is ignored and the form disables its submit. */
  readonly saving = signal(false);

  /** Why the last save failed, or null. The dialog stays open while it is set. */
  readonly saveError = signal<string | null>(null);

  /** Why the last delete failed, or null. */
  readonly removeError = signal<string | null>(null);

  readonly searchQuery = signal('');
  readonly priorityOnly = signal(false);

  /** The id of the mission being edited, '' for a new one, or null when closed. */
  readonly editing = signal<string | null>(null);

  readonly filtered = computed(() => {
    const q = this.searchQuery().toLowerCase();
    const priorityOnly = this.priorityOnly();
    return this.missions()
      .filter((m) => !priorityOnly || m.priority)
      .filter((m) => !q || m.codename.toLowerCase().includes(q) || m.objective.toLowerCase().includes(q));
  });

  readonly threatIdOptions = computed(() =>
    this.threatService.threats().map((t) => ({ value: t.id, label: t.designation })),
  );

  /** Why the threat picker has no choices, or null: a threat list that failed to load is not an empty list. */
  readonly optionsError = computed(() =>
    this.threatService.error() ? 'Could not load the threats to choose from. Try again later.' : null,
  );

  readonly editingMission = computed(() => {
    const id = this.editing();
    return id ? this.missionService.byId(id) : undefined;
  });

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
    this.missionService.reload();
  }

  /** Saves, then closes the dialog it came from. A refused save sets saveError and leaves the dialog open. */
  async save(model: MissionFormModel, dialog: { close(): void }): Promise<void> {
    const id = this.editing();
    if (this.saving()) return;
    this.saving.set(true);
    this.saveError.set(null);
    try {
      if (id) {
        await this.missionService.update(id, model);
      } else {
        await this.missionService.create(model);
      }
    } catch (error) {
      this.saveError.set(describeWriteFailure(error, 'Could not save the mission'));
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
      await this.missionService.remove(id);
    } catch (error) {
      this.removeError.set(describeWriteFailure(error, 'Could not delete the mission'));
      return;
    }
    if (this.editing() === id) this.editing.set(null);
  }
}
