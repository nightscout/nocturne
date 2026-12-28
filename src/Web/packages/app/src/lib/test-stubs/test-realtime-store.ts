import {
  createRealtimeStore,
  type ListRead,
  type ReadList,
  type RealtimeStore,
} from "#lib/stores/realtime-store.svelte.js";
import type { ReadGap } from "#lib/stores/window-list.svelte.js";

/**
 * The realtime store a harness mounts under: never initialized, so no socket opens. Call it during
 * component init.
 */
export function createTestRealtimeStore(): RealtimeStore {
  const store = createRealtimeStore({
    url: "",
    reconnectAttempts: 0,
    reconnectDelay: 0,
    maxReconnectDelay: 0,
    pingTimeout: 0,
    pingInterval: 0,
  });
  store.readsLiveData = () => false;
  return store;
}

/** Puts the store where `initialize()` leaves it until the first reads land. */
export function awaitFirstReads(store: RealtimeStore): void {
  store.readsLiveData = () => true;
  store.currentReadingLoaded = false;
  store.isReady = false;
}

/**
 * Sets how a list's latest read ended, as `initialize()` would, on a store that is never
 * initialized. A failed read leaves `gap`, which is every row ever unless given.
 */
export function setListRead(
  store: RealtimeStore,
  list: ReadList,
  read: ListRead,
  gap: ReadGap = { fromMs: 0, toMs: Infinity }
): void {
  const fields = store as unknown as {
    lists: Partial<Record<ReadList, { gap: ReadGap | null; refused: boolean }>>;
    failed: Partial<Record<ReadList, boolean>>;
    trackerAccess: "allowed" | "withheld";
  };
  const held = fields.lists[list];
  if (held) {
    held.gap = read === "failed" ? gap : null;
    held.refused = read === "refused";
    return;
  }
  fields.failed[list] = read === "failed";
  if (list === "trackers") fields.trackerAccess = read === "refused" ? "withheld" : "allowed";
}
