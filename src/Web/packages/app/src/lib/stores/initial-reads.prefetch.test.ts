import { readFileSync } from "node:fs";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// The preference stores read the DOM at import, so the browser flag is raised only for the test.
const env = vi.hoisted(() => ({ browser: false }));

vi.mock("$app/env", () => ({
  get browser() {
    return env.browser;
  },
  dev: false,
  building: false,
  version: "test",
}));

vi.mock("svelte-sonner", () => ({
  toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn() }),
}));

import { resetBrowserClients } from "#lib/api/browser-clients.js";
import { RECENT_READINGS, RealtimeStore } from "./realtime-store.svelte";
import type { InitialReads } from "./initial-reads";

const SCRIPT = readFileSync(new URL("./initial-reads.prefetch.js", import.meta.url), "utf8");
const NOW = new Date("2026-10-10T12:34:56.789Z");

interface Call {
  url: string;
  headers: unknown;
  credentials?: string;
}

function emptyResponse(): Promise<Response> {
  return Promise.resolve(new Response(JSON.stringify({ data: [] }), { status: 200 }));
}

interface ScriptWindow {
  __nocturneInitialReads?: InitialReads;
  __nocturneShareHost?: boolean;
}

function runScript(shareHost = false): { calls: Call[]; window: ScriptWindow } {
  const calls: Call[] = [];
  const window: ScriptWindow = shareHost ? { __nocturneShareHost: true } : {};
  const fetchStub = (url: string, init?: RequestInit) => {
    calls.push({
      url,
      headers: init?.headers,
      credentials: init?.credentials,
    });
    return emptyResponse();
  };
  new Function("window", "fetch", SCRIPT)(window, fetchStub);
  return { calls, window };
}

describe("initial reads prefetch script", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(NOW);
    resetBrowserClients();
    env.browser = true;
  });

  afterEach(() => {
    env.browser = false;
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  /** The URLs a store reads while it initializes, from the clock the script stashed. */
  async function storeRequests(clock: number, shareHost: boolean): Promise<Call[]> {
    const storeCalls: Call[] = [];
    const liveFetch = (url: string, init?: RequestInit) => {
      storeCalls.push({ url, headers: init?.headers, credentials: init?.credentials });
      return emptyResponse();
    };
    vi.stubGlobal("document", {
      visibilityState: "visible",
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
    });
    vi.stubGlobal("window", {
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      fetch: liveFetch,
      // Same clock as the script, nothing parked: every read goes to the live fetch.
      __nocturneInitialReads: { now: clock, responses: new Map() },
    });
    const store = new RealtimeStore({
      url: "http://localhost",
      shareHost,
      reconnectAttempts: 0,
      reconnectDelay: 0,
      maxReconnectDelay: 0,
      pingTimeout: 0,
      pingInterval: 0,
    });
    const socket = (
      store as unknown as { websocketClient: { connect(): void; prefetchTicket(): void } }
    ).websocketClient;
    socket.connect = vi.fn();
    socket.prefetchTicket = vi.fn();

    vi.setSystemTime(new Date(NOW.getTime() + 1_500));
    let initialized = false;
    const initializing = store.initialize().then(() => (initialized = true));
    for (let tick = 0; tick < 20 && !initialized; tick++) await vi.advanceTimersByTimeAsync(0);
    expect(initialized).toBe(true);
    await initializing;
    store.destroy();
    return storeCalls;
  }

  it("requests the URLs the realtime store requests, in the same shape", async () => {
    const { calls: prefetched, window: scriptWindow } = runScript();
    const storeCalls = await storeRequests(scriptWindow.__nocturneInitialReads!.now, false);

    expect(prefetched).toHaveLength(11);
    // The store also falls back to the latest readings when the window holds few; that read is conditional.
    const fallback = `/api/v4/glucose/sensor/trusted?limit=${RECENT_READINGS}`;
    expect(
      storeCalls
        .map((c) => c.url)
        .filter((url) => url !== fallback)
        .sort()
    ).toEqual(prefetched.map((c) => c.url).sort());
    for (const call of prefetched) {
      expect(call.headers).toEqual({ Accept: "application/json" });
      expect(call.credentials).toBe("include");
    }
    for (const call of storeCalls) {
      expect(call.headers).toEqual({ Accept: "application/json" });
      expect(call.credentials).toBe("include");
    }
  });

  it("asks for the current therapy state off a share host, and on one neither the script nor the store does", async () => {
    const THERAPY_STATE = "/api/v4/current-therapy-state";
    const member = runScript();
    const share = runScript(true);
    const memberStore = await storeRequests(member.window.__nocturneInitialReads!.now, false);
    const shareStore = await storeRequests(share.window.__nocturneInitialReads!.now, true);

    expect(member.calls.map((c) => c.url)).toContain(THERAPY_STATE);
    expect(memberStore.map((c) => c.url)).toContain(THERAPY_STATE);
    expect(share.calls.map((c) => c.url)).not.toContain(THERAPY_STATE);
    expect(share.calls).toHaveLength(member.calls.length - 1);
    expect(shareStore.map((c) => c.url)).not.toContain(THERAPY_STATE);
    expect(shareStore).toHaveLength(memberStore.length - 1);
  });

  it("stashes the clock and one pending response per URL", () => {
    const { calls, window } = runScript();
    const stash = window.__nocturneInitialReads!;
    expect(stash.now).toBe(NOW.getTime());
    expect([...stash.responses.keys()].sort()).toEqual(calls.map((c) => c.url).sort());
  });

  it("does nothing when fetch is unavailable", () => {
    const window: ScriptWindow = {};
    new Function("window", "fetch", SCRIPT)(window, undefined);
    expect(window.__nocturneInitialReads).toBeUndefined();
  });

  it("does not throw when fetch throws", () => {
    const window: ScriptWindow = {};
    const run = () =>
      new Function("window", "fetch", SCRIPT)(window, () => {
        throw new Error("blocked");
      });
    expect(run).not.toThrow();
  });
});
