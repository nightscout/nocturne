import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";

/**
 * Re-reads a query of the active trackers or of the tracker history each time a realtime tracker
 * event changes what it lists.
 *
 * A page outside the realtime store's context never refreshes.
 *
 * Call during component initialization: the watch is an `$effect`.
 */
export function refreshOnTrackerChange(
  list: "active" | "history",
  query: { refresh(): Promise<unknown> }
): void {
  const realtimeStore = tryGetRealtimeStore();
  const read = () =>
    list === "active"
      ? realtimeStore?.trackerActiveRevision
      : realtimeStore?.trackerHistoryRevision;
  let seen = read();

  $effect(() => {
    const revision = read();
    if (revision === seen) return;
    seen = revision;
    void query.refresh().catch(() => {});
  });
}
