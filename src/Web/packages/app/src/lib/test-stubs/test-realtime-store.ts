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
  return createRealtimeStore({
    url: "",
    reconnectAttempts: 0,
    reconnectDelay: 0,
    maxReconnectDelay: 0,
    pingTimeout: 0,
    pingInterval: 0,
  });
}

/**
 * Sets how a list's latest read ended, as `initialize()` would, on a store that is never
 * initialized. A failed read leaves `gap` open, which is everything up to now unless given.
 */
export function setListRead(
  store: RealtimeStore,
  list: ReadList,
  read: ListRead,
  gap: ReadGap = { fromMs: 0, toMs: Date.now() }
): void {
  const { lists, failed } = store as unknown as {
    lists: Partial<Record<ReadList, { gap: ReadGap | null }>>;
    failed: Partial<Record<ReadList, boolean>>;
  };
  const held = lists[list];
  if (held) held.gap = read === "failed" ? gap : null;
  else failed[list] = read === "failed";
}
