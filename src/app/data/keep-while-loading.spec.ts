import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { keepWhileLoading } from './keep-while-loading';

describe('keepWhileLoading', () => {
  it('holds the last list while a reload empties the source, then takes the fresh one', () => {
    TestBed.runInInjectionContext(() => {
      const items = signal<readonly string[]>([]);
      const loading = signal(true);
      const kept = keepWhileLoading(items, loading);
      TestBed.tick();
      expect(kept()).toEqual([]);

      items.set(['a', 'b']);
      loading.set(false);
      TestBed.tick();
      expect(kept()).toEqual(['a', 'b']);

      // A reload begins: the source resets to empty and reports loading.
      items.set([]);
      loading.set(true);
      TestBed.tick();
      expect(kept()).toEqual(['a', 'b']);

      items.set(['a']);
      loading.set(false);
      TestBed.tick();
      expect(kept()).toEqual(['a']);
    });
  });

  it('follows a source that keeps its value while it reloads', () => {
    TestBed.runInInjectionContext(() => {
      const items = signal<readonly string[]>(['a', 'b']);
      const loading = signal(false);
      const kept = keepWhileLoading(items, loading);
      TestBed.tick();

      // A delete shows its result at once and then reloads: the list is non-empty, so it is not held back.
      items.set(['a']);
      loading.set(true);
      TestBed.tick();
      expect(kept()).toEqual(['a']);
    });
  });

  it('shows an empty list once loading has finished', () => {
    TestBed.runInInjectionContext(() => {
      const items = signal<readonly string[]>(['a']);
      const loading = signal(false);
      const kept = keepWhileLoading(items, loading);
      TestBed.tick();

      items.set([]);
      expect(kept()).toEqual([]);
    });
  });
});
