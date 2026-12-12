import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { RealtimeStore } from "./realtime-store.svelte";
import { resetBrowserClients } from "#lib/api/browser-clients.js";

const TRACKER_DEFINITIONS = "/api/v4/trackers/definitions";

const bolus = { id: "bolus-1", mills: 1_000, insulin: 2 };

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { "Content-Type": "application/json" },
  });
}

function answerFor(url: string): Response {
  if (url.includes("/profile/summary")) return json({ units: "mg/dL" });
  if (url.includes("/trackers/") || url.includes("/notifications")) return json([]);
  if (url.includes("/boluses")) return json({ data: [bolus] });
  return json({ data: [] });
}

describe("the realtime store's starting reads", () => {
  let expire: () => void;
  let store: RealtimeStore;

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval"] });
    const deadline = new AbortController();
    expire = () => deadline.abort(new DOMException("timed out", "TimeoutError"));
    vi.spyOn(AbortSignal, "timeout").mockReturnValue(deadline.signal);
    vi.spyOn(window, "fetch").mockImplementation((input, init) => {
      const url = String(input);
      if (!url.includes(TRACKER_DEFINITIONS)) return Promise.resolve(answerFor(url));
      return new Promise<Response>((_, reject) => {
        init?.signal?.addEventListener("abort", () => reject(init.signal!.reason));
      });
    });
    resetBrowserClients();
    store = new RealtimeStore({
      url: "http://localhost",
      reconnectAttempts: 0,
      reconnectDelay: 0,
      maxReconnectDelay: 0,
      pingTimeout: 0,
      pingInterval: 0,
    });
    const socket = (store as unknown as { websocketClient: Record<string, () => void> })
      .websocketClient;
    socket.connect = vi.fn();
    socket.prefetchTicket = vi.fn();
  });

  afterEach(() => {
    store.destroy();
    resetBrowserClients();
    vi.restoreAllMocks();
    vi.useRealTimers();
  });

  it("ends one read that never answers at the deadline and applies the reads that did", async () => {
    const initialized = store.initialize();
    await vi.advanceTimersByTimeAsync(0);
    expect(store.isReady).toBe(false);

    expire();
    await expect
      .poll(async () => {
        await vi.advanceTimersByTimeAsync(10);
        return store.isReady;
      })
      .toBe(true);
    await initialized;

    expect(store.isReady).toBe(true);
    expect(store.profile).toEqual({ units: "mg/dL" });
    expect(store.boluses).toEqual([bolus]);
    expect(store.trackerDefinitions).toEqual([]);
  });
});
