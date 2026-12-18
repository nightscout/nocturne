import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("$app/env", () => ({ browser: true, dev: false, building: false, version: "test" }));

import {
  BROWSER_READ_DEADLINE_MS,
  bolusClient,
  notificationsClient,
  resetBrowserClients,
} from "./browser-clients";
import type { InitialReads } from "#lib/stores/initial-reads.js";

const URL = "/api/v4/notifications";

describe("browser clients with prefetched reads", () => {
  const liveFetch = vi.fn();

  beforeEach(() => {
    liveFetch.mockReset();
    liveFetch.mockRejectedValue(new Error("network"));
    const parked: InitialReads = {
      now: Date.now(),
      responses: new Map([[URL, Promise.resolve(new Response("[]", { status: 200 }))]]),
    };
    vi.stubGlobal("window", { fetch: liveFetch, __nocturneInitialReads: parked });
    resetBrowserClients();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    resetBrowserClients();
  });

  it("answers the first matching call from the stash and the second from the network", async () => {
    const client = notificationsClient();

    await expect(client.getNotifications()).resolves.toEqual([]);
    expect(liveFetch).not.toHaveBeenCalled();

    await expect(client.getNotifications()).rejects.toThrow("network");
    expect(liveFetch).toHaveBeenCalledOnce();
    expect(liveFetch.mock.calls[0][0]).toBe(URL);
  });

  describe("read deadline", () => {
    let expire: () => void;
    let timeoutMs: number | undefined;

    beforeEach(() => {
      const controller = new AbortController();
      expire = () => controller.abort(new DOMException("timed out", "TimeoutError"));
      vi.spyOn(AbortSignal, "timeout").mockImplementation((ms) => {
        timeoutMs = ms;
        return controller.signal;
      });
      vi.stubGlobal("window", { fetch: hangingFetch(), __nocturneInitialReads: undefined });
      resetBrowserClients();
    });

    afterEach(() => {
      vi.restoreAllMocks();
    });

    function hangingFetch() {
      return vi.fn(
        (_url: string, init?: RequestInit) =>
          new Promise<Response>((_, reject) => {
            init?.signal?.addEventListener("abort", () => reject(init.signal!.reason));
          })
      );
    }

    it("ends a read that never answers at the deadline", async () => {
      const read = notificationsClient().getNotifications();
      const outcome = expect(read).rejects.toMatchObject({ name: "TimeoutError" });

      expire();

      await outcome;
      expect(timeoutMs).toBe(BROWSER_READ_DEADLINE_MS);
    });

    it("ends a prefetched read that never answers at the deadline", async () => {
      vi.stubGlobal("window", {
        fetch: vi.fn(),
        __nocturneInitialReads: {
          now: Date.now(),
          responses: new Map([[URL, new Promise<Response>(() => {})]]),
        } satisfies InitialReads,
      });
      resetBrowserClients();

      const read = notificationsClient().getNotifications();
      const outcome = expect(read).rejects.toMatchObject({ name: "TimeoutError" });
      expire();

      await outcome;
    });

    it("keeps the caller's own signal as well as the deadline", async () => {
      const caller = new AbortController();
      const read = notificationsClient().getNotifications(caller.signal);
      const outcome = expect(read).rejects.toMatchObject({ name: "AbortError" });

      caller.abort(new DOMException("cancelled", "AbortError"));

      await outcome;
    });

    it("still ends a read at the deadline when the caller passed a signal", async () => {
      const caller = new AbortController();
      const read = notificationsClient().getNotifications(caller.signal);
      const outcome = expect(read).rejects.toMatchObject({ name: "TimeoutError" });

      expire();

      await outcome;
    });

    it("does not put the deadline on a write", async () => {
      const fetchSpy = vi.fn(() => Promise.resolve(new Response("{}", { status: 200 })));
      vi.stubGlobal("window", { fetch: fetchSpy, __nocturneInitialReads: undefined });
      resetBrowserClients();
      timeoutMs = undefined;

      await bolusClient()
        .create({} as never)
        .catch(() => {});

      expect(fetchSpy).toHaveBeenCalledOnce();
      const [, init] = fetchSpy.mock.calls[0] as unknown as [string, RequestInit];
      expect(init.method).toBe("POST");
      expect(init.signal).toBeUndefined();
      expect(timeoutMs).toBeUndefined();
    });
  });
});
