// @vitest-environment node
import { describe, expect, it, vi } from "vitest";

vi.mock("svelte", async (original) => ({
  ...(await original<typeof import("svelte")>()),
  setContext: vi.fn(),
}));

import { createRealtimeStore } from "./realtime-store.svelte";
import type { Entry } from "#lib/websocket/types.js";
import type { FirstReading } from "./first-reading";

const config = { url: "", reconnectAttempts: 0, reconnectDelay: 0 } as Parameters<
  typeof createRealtimeStore
>[0];
const served = { type: "sgv", mills: 1, sgv: 104, served: {} } as FirstReading;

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

  describe("with its own copy of the document's reading", () => {
    const reading = { type: "sgv", mills: 1000, sgv: 104, served: { delta: -3 } } as FirstReading;
    const holding = (entry: Entry) => {
      const store = createRealtimeStore(config);
      store.firstReading = reading;
      store.entries = [entry];
      store.currentReadingLoaded = true;
      return store.currentEntry;
    };

    it("keeps what the server said of it", () => {
      const entry = { _id: "a", type: "sgv", mills: 1000, sgv: 104, direction: "Flat" };

      expect(holding(entry)).toEqual({ ...entry, served: { delta: -3 } });
    });

    it.each([
      ["a corrected value", { type: "sgv", mills: 1000, sgv: 105 }],
      ["a later time", { type: "sgv", mills: 2000, sgv: 104 }],
    ])("gives none of it to %s", (_name, entry) => {
      expect(holding(entry)).toEqual(entry);
    });
  });
});
