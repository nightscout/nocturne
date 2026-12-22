// @vitest-environment node
import { describe, expect, it, vi } from "vitest";

vi.mock("svelte", async (original) => ({
  ...(await original<typeof import("svelte")>()),
  setContext: vi.fn(),
}));

import { createRealtimeStore } from "./realtime-store.svelte";
import type { FirstReading } from "./first-reading";

const config = { url: "", reconnectAttempts: 0, reconnectDelay: 0 } as Parameters<
  typeof createRealtimeStore
>[0];
const served = { type: "sgv", mills: 1, sgv: 104, served: {}, servedAt: 1 } as FirstReading;

describe("createRealtimeStore on the server", () => {
  it("gives each render a store of its own, so no render reads another viewer's reading", () => {
    const first = createRealtimeStore(config);
    first.firstReading = served;

    const second = createRealtimeStore(config);

    expect(second).not.toBe(first);
    expect(second.currentEntry).toBeNull();
  });

  it("drops the document's reading once the store's own read holds none", () => {
    const store = createRealtimeStore(config);
    store.firstReading = served;
    expect(store.currentEntry).toEqual(served);

    store.currentReadingLoaded = true;

    expect(store.currentEntry).toBeNull();
  });
});
