import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { getSummary } from "#lib/api/generated/summaries.generated.remote.js";
import {
  openRequests,
  refreshEveryQuery,
  router,
  type OpenRequest,
} from "#lib/test-stubs/kit-client.js";
import {
  CHANGE_SETTLE_MS,
  SUMMARY_CHECK_MS,
  SUMMARY_DEADLINE_MS,
  SUMMARY_MAX_AGE_MS,
  keepSummaryFresh,
  keptSummary,
  serverTime,
} from "./current-glucose-status.svelte";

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

interface Request {
  answer(serverMills: number): Promise<void>;
  fail(): Promise<void>;
}

let opened: OpenRequest[];
const realTimeout = globalThis.setTimeout.bind(globalThis);
const roots: Array<() => void> = [];
const source = $state({ currentEntry: null, firstReading: null, statusRevision: 0 });

/** Lets what Kit and the store do with an answer run to its end. */
async function settle() {
  await new Promise((resolve) => realTimeout(resolve, 5));
  await vi.advanceTimersByTimeAsync(1);
}

/** The requests so far, each settled once it was answered. */
function requestAt(index: number): Request {
  const request = opened[index];
  return {
    answer: async (serverMills) => {
      request.answer({ serverMills });
      await settle();
    },
    fail: async () => {
      request.fail();
      await settle();
    },
  };
}

async function start(): Promise<() => void> {
  const end = $effect.root(() => keepSummaryFresh(source, () => true));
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

// The store keeps the difference it knows from case to case. Each case's server is an hour further
// ahead than the last one's, so that difference is impossible and the case starts without one.
let serverAhead = 0;

const served = (at: number) => at + serverAhead;

/** How much later than the server's the store's time is. Below 0, a value shows past its hold. */
const errorMs = () => serverTime(0) - serverAhead;

/** Ends the reads a case left open: an answer that lands a day later drops them. */
async function forgetOpenReads() {
  vi.setSystemTime(Date.now() + 24 * 3_600_000);
  getSummary().set({});
  (await start())();
}

beforeEach(() => {
  serverAhead += 3_600_000;
  vi.useFakeTimers({
    toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval", "Date"],
  });
  opened = openRequests("summary/getSummary");
});

afterEach(async () => {
  while (roots.length) roots.pop()!();
  await forgetOpenReads();
  roots.length = 0;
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

  expect(keptSummary()?.serverMills).toBe(at);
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

  expect(keptSummary()?.serverMills).toBe(at);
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

it("comes back to the exact difference after a request that never answers", async () => {
  await start();
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
  await requestAt(1).answer(served(Date.now()));
  expect(errorMs()).toBeGreaterThanOrEqual(SUMMARY_CHECK_MS);

  for (let waited = 0; waited <= SUMMARY_MAX_AGE_MS; waited += SUMMARY_CHECK_MS) {
    await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
    const request =
      opened.length > 2 + waited / SUMMARY_CHECK_MS ? requestAt(opened.length - 1) : await read();
    await request.answer(served(Date.now()));
  }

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

  expect(keptSummary()).toBeUndefined();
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

  expect(keptSummary()).toBeUndefined();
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
