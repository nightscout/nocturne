import {
  createRealtimeStore,
  type RealtimeStore,
} from "#lib/stores/realtime-store.svelte.js";

/**
 * The realtime store a harness mounts under: never initialized, so no socket
 * opens. Call it during component init.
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
