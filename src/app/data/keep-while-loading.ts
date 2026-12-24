import { effect, linkedSignal, type Signal } from '@angular/core';

/**
 * A generated list resets to empty while it reloads, which it does whenever an entity it references changes.
 * A screen that shows that list would flash its empty state after every unrelated edit. This keeps the last
 * non-empty list on screen until the fresh one arrives. A reload that keeps its value (after a write) is not
 * touched: only an empty list reported as loading is replaced by the previous one. Call it where an injection
 * context exists, such as a field initializer.
 */
export function keepWhileLoading<T>(list: Signal<readonly T[]>, loading: Signal<boolean>): Signal<readonly T[]> {
  const kept = linkedSignal<{ items: readonly T[]; loading: boolean }, readonly T[]>({
    source: () => ({ items: list(), loading: loading() }),
    computation: (source, previous) =>
      source.loading && source.items.length === 0 && previous ? previous.value : source.items,
  });
  // Read it whenever it changes, so `previous` is always the list that was last on screen even if no template is reading it.
  effect(() => kept());
  return kept.asReadonly();
}
