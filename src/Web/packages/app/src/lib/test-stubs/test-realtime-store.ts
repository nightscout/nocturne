import {
  createRealtimeStore,
  type ListRead,
  type ReadList,
  type RealtimeStore,
} from "#lib/stores/realtime-store.svelte.js";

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
 * initialized.
 */
export function setListRead(store: RealtimeStore, list: ReadList, read: ListRead): void {
  const { lists, failed } = store as unknown as {
    lists: Partial<Record<ReadList, { failed: boolean }>>;
    failed: Partial<Record<ReadList, boolean>>;
  };
  const held = lists[list];
  if (held) held.failed = read === "failed";
  else failed[list] = read === "failed";
}
