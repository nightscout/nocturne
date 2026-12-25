import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import type { V4SummaryResponse } from "@nocturne/api-client";
import { getSummary } from "#lib/api/generated/summaries.generated.remote.js";
import {
  openRequests,
  refreshEveryQuery,
  router,
  type OpenRequest,
} from "#lib/test-stubs/kit-client.js";
import { freshServerClock, serverTime } from "#lib/test-stubs/fresh-server-clock.js";
import {
  CHANGE_SETTLE_MS,
  SUMMARY_CHECK_MS,
  SUMMARY_DEADLINE_MS,
} from "./current-glucose-status.svelte";

vi.mock(
  "#lib/stores/server-clock.svelte.js",
  () => import("#lib/test-stubs/fresh-server-clock.js")
);
vi.mock(
  "../../../node_modules/@sveltejs/kit/src/runtime/client/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).router
);
vi.mock(
  "../../../node_modules/@sveltejs/kit/src/runtime/app/state/client.svelte.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).state
);
vi.mock(
  "../../../node_modules/@sveltejs/kit/src/runtime/app/paths/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).paths
);
vi.mock("#lib/api/generated/summaries.generated.remote.js", async () => {
  const { query } = await import(
    // @ts-expect-error -- Kit publishes no path to it
    "../../../node_modules/@sveltejs/kit/src/runtime/client/remote-functions/query/index.js"
  );
  return { getSummary: query("summary/getSummary") };
});
vi.mock("#lib/api/summary-read.remote.js", async () => {
  const { command } = await import(
    // @ts-expect-error -- Kit publishes no path to it
    "../../../node_modules/@sveltejs/kit/src/runtime/client/remote-functions/command.svelte.js"
  );
  return { readSummary: command("summary/readSummary") };
});

type Store = typeof import("./current-glucose-status.svelte");

let cases = 0;

/** The store as a page that just loaded has it: it keeps what it knows of the clocks for good. */
async function freshStore(): Promise<Store> {
  await freshServerClock();
  return import(/* @vite-ignore */ `./current-glucose-status.svelte.ts?case=${++cases}`);
}

interface Request {
  answer(serverMills: number, over?: V4SummaryResponse): Promise<void>;
  fail(): Promise<void>;
}

let store: Store;
let opened: OpenRequest[];
const realTimeout = globalThis.setTimeout.bind(globalThis);
const roots: Array<() => void> = [];
const source = $state({
  currentEntry: null,
  firstReading: null,
  statusRevision: 0,
  newestReadings: "",
  heldReading: null,
});

/** Lets what Kit and the store do with an answer run to its end. */
async function settle() {
  await new Promise((resolve) => realTimeout(resolve, 5));
  await vi.advanceTimersByTimeAsync(1);
}

/** The requests so far, each settled once it was answered. */
function requestAt(index: number): Request {
  const request = opened[index];
  return {
    answer: async (serverMills, over) => {
      request.answer({ serverMills, ...over });
      await settle();
    },
    fail: async () => {
      request.fail();
      await settle();
    },
  };
}

async function start(): Promise<() => void> {
  const end = $effect.root(() => store.keepSummaryFresh(source, () => true));
  roots.push(end);
  flushSync();
  await settle();
  return end;
}

/** Starts a read as a change of a record does, and gives its request. */
async function read(): Promise<Request> {
  const before = opened.length;
  source.statusRevision++;
  flushSync();
  await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);
  expect(opened).toHaveLength(before + 1);
  return requestAt(before);
}

// The server's clock is ahead, so a difference that was never taken is not taken for a good one.
const serverAhead = 3_600_000;

const served = (at: number) => at + serverAhead;

/** How much later than the server's the store's time is. Below 0, a value shows past its hold. */
const errorMs = () => serverTime(0) - serverAhead;

beforeEach(async () => {
  store = await freshStore();
  vi.useFakeTimers({
    toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval", "Date"],
  });
  opened = openRequests();
});

afterEach(() => {
  while (roots.length) roots.pop()!();
  router.query_map.clear();
  vi.restoreAllMocks();
  vi.useRealTimers();
});

const inTime = (error: number) => {
  expect(error).toBeGreaterThanOrEqual(0);
  expect(error).toBeLessThan(1000);
};

it("dates a first load that answers after a later read failed from its own ask", async () => {
  await start();
  const at = served(Date.now() + 100);
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
  await requestAt(1).fail();
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
  expect(opened).toHaveLength(3);

  await requestAt(0).answer(at);

  expect(store.keptSummary()?.serverMills).toBe(at);
  inTime(errorMs());

  await requestAt(2).answer(served(Date.now()));
  inTime(errorMs());
});

it("dates a read that answers after a later one failed from its own ask", async () => {
  await start();
  await requestAt(0).answer(served(Date.now()));
  const hung = await read();
  const at = served(Date.now() + 100);
  await vi.advanceTimersByTimeAsync(SUMMARY_DEADLINE_MS);
  await (await read()).fail();
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
  await read();

  await hung.answer(at);

  expect(store.keptSummary()?.serverMills).toBe(at);
  inTime(errorMs());
});

it("dates a read that answers after a later one was answered", async () => {
  await start();
  const slow = requestAt(0);
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
  await requestAt(1).answer(served(Date.now()));
  expect(errorMs()).toBeGreaterThanOrEqual(0);
  const next = await read();

  // The request was held up on its way to the server.
  await slow.answer(served(Date.now() - 500));
  expect(errorMs()).toBeGreaterThanOrEqual(0);
  await next.answer(served(Date.now()));

  expect(errorMs()).toBeGreaterThanOrEqual(0);
});

it("takes the exact difference from its own read while the first load never answers", async () => {
  await start();
  await vi.advanceTimersByTimeAsync(3 * SUMMARY_CHECK_MS);

  await requestAt(opened.length - 1).answer(served(Date.now()));

  inTime(errorMs());
});

it("reads once for the end of a value after a first load that was slow", async () => {
  await start();
  await vi.advanceTimersByTimeAsync(SUMMARY_DEADLINE_MS - 1000);
  const basal = { holdsUntilMills: served(Date.now() + 20_000) };
  await requestAt(0).answer(served(Date.now()), { basal });
  expect(errorMs()).toBeGreaterThan(20_000);

  await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);
  await requestAt(1).answer(served(Date.now()), { basal });
  inTime(errorMs());
  await vi.advanceTimersByTimeAsync(15_000);

  expect(opened).toHaveLength(2);
});

it("dates a first load that answers after a read of `refreshAll` failed", async () => {
  await start();
  const at = served(Date.now() + 100);
  refreshEveryQuery();
  await settle();
  await requestAt(1).fail();
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);

  await requestAt(0).answer(at);

  inTime(errorMs());
});

it("dates a read that answers after `refreshAll` was answered in between", async () => {
  await start();
  await requestAt(0).answer(served(Date.now()));
  const hung = await read();
  refreshEveryQuery();
  await settle();
  await requestAt(2).answer(served(Date.now()));
  await vi.advanceTimersByTimeAsync(SUMMARY_DEADLINE_MS);
  const at = served(Date.now() - 20_000);
  await read();

  await hung.answer(at);

  expect(store.keptSummary()?.serverMills).toBe(at);
  inTime(errorMs());
});

it("takes the exact difference from the retry of a first load that failed", async () => {
  await start();
  await requestAt(0).fail();
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);

  await requestAt(1).answer(served(Date.now()));

  inTime(errorMs());
});

it("takes the exact difference from the first answer after several failures", async () => {
  await start();
  await requestAt(0).fail();
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
  await requestAt(1).fail();
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);

  await requestAt(2).answer(served(Date.now()));

  inTime(errorMs());
});

it("starts no read that waited once the store is not kept", async () => {
  const end = await start();
  await requestAt(0).answer(served(Date.now()));
  await read();
  source.statusRevision++;
  flushSync();
  await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);

  end();
  await vi.advanceTimersByTimeAsync(SUMMARY_DEADLINE_MS);

  expect(opened).toHaveLength(2);
});

it("does not hold an answer that lands while the store is not kept", async () => {
  const end = await start();
  await requestAt(0).answer(served(Date.now()));
  const open = await read();
  end();
  await open.answer(served(Date.now()));
  router.query_map.clear();

  await start();

  expect(store.keptSummary()).toBeUndefined();
});

it("does not date an answer it already had from a read that a failure ended", async () => {
  getSummary().set({ serverMills: served(Date.now()) });
  await vi.advanceTimersByTimeAsync(10_000);
  await start();
  expect(opened).toHaveLength(1);
  await Promise.all([
    getSummary()
      .refresh()
      .catch(() => {}),
    requestAt(1).fail(),
  ]);

  expect(store.keptSummary()).toBeUndefined();
});

it("dates the answer to a read of `refreshAll` from when that started", async () => {
  await start();
  await requestAt(0).fail();
  refreshEveryQuery();
  await settle();
  const at = served(Date.now() + 100);
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
  await read();

  await requestAt(1).answer(at);

  inTime(errorMs());
});

it("dates a read that was open while the store was not kept from its own ask", async () => {
  const end = await start();
  const at = served(Date.now() + 100);
  end();
  await vi.advanceTimersByTimeAsync(20_000);
  await start();

  await requestAt(0).answer(at);

  inTime(errorMs());
});

describe("after a clock was set", () => {
  const HOUR = 3_600_000;

  beforeEach(async () => {
    await start();
    await requestAt(0).answer(served(Date.now()));
  });

  it("takes the new difference from its own read", async () => {
    await (await read()).answer(served(Date.now()) + HOUR);

    inTime(errorMs() - HOUR);
  });

  it("reads again for an answer to `refreshAll`, which does not show when it was asked", async () => {
    await vi.advanceTimersByTimeAsync(10_000);
    refreshEveryQuery();
    await settle();
    await requestAt(1).answer(served(Date.now()) + HOUR);
    expect(opened).toHaveLength(3);

    await requestAt(2).answer(served(Date.now()) + HOUR);

    inTime(errorMs() - HOUR);
  });
});
