import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";

/**
 * Re-reads a tracker history query each time a realtime tracker Complete or Delete changes it.
 *
 * A page outside the realtime store's context never refreshes.
 *
 * Call during component initialization: the watch is an `$effect`.
 */
export function refreshHistoryOnTrackerChange(query: { refresh(): Promise<unknown> }): void {
  const realtimeStore = tryGetRealtimeStore();
  let seen = realtimeStore?.trackerHistoryRevision;

  $effect(() => {
    const revision = realtimeStore?.trackerHistoryRevision;
    if (revision === seen) return;
    seen = revision;
    void query.refresh().catch(() => {});
  });
}
