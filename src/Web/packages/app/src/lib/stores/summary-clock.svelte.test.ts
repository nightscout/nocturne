import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { getSummary } from "#lib/api/generated/summaries.generated.remote.js";
import {
  init_transport,
  stringify,
  // @ts-expect-error -- Kit publishes no path to it
} from "../../../node_modules/@sveltejs/kit/src/runtime/app/internal/transport.js";
import {
  CHANGE_SETTLE_MS,
  SUMMARY_CHECK_MS,
  SUMMARY_DEADLINE_MS,
  SUMMARY_MAX_AGE_MS,
  keepSummaryFresh,
  keptSummary,
  serverTime,
} from "./current-glucose-status.svelte";

// Kit's own query code runs here, because the subject is how it settles reads and applies late
// answers. Only its router and page state are stood in for.
const kit = vi.hoisted(() => ({
  queries: new Map<string, unknown>(),
  responses: {} as Record<string, unknown>,
}));
vi.mock("../../../node_modules/@sveltejs/kit/src/runtime/client/client.js", () => ({
  app: { decoders: {} },
  query_map: kit.queries,
  live_query_map: new Map(),
  query_responses: kit.responses,
  _goto: () => {},
  handle_error: async (error: { body: object }) => error.body,
}));
vi.mock("../../../node_modules/@sveltejs/kit/src/runtime/app/state/client.svelte.js", () => ({
  navigating: null,
  page: { url: new URL("http://localhost/") },
  notify_version: () => {},
}));
vi.mock("../../../node_modules/@sveltejs/kit/src/runtime/app/paths/client.js", () => ({
  base: "",
  app_dir: "_app",
}));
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

const requests: Request[] = [];
const roots: Array<() => void> = [];
const source = $state({ currentEntry: null, firstReading: null, statusRevision: 0 });

/** Lets what Kit and the store do with an answer run to its end. */
const settle = () => vi.advanceTimersByTimeAsync(1);

function openRequest(): Promise<Response> {
  return new Promise((resolve) => {
    const respond = async (body: object) => {
      resolve({
        ok: true,
        status: 200,
        headers: new Headers(),
        json: async () => body,
      } as Response);
      await settle();
    };
    requests.push({
      answer: (serverMills) =>
        respond({
          type: "result",
          data: stringify({ q: { "summary/getSummary/": { v: { serverMills } } } }),
        }),
      fail: () => respond({ type: "error", error: { status: 500, message: "down" } }),
    });
  });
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
  const before = requests.length;
  source.statusRevision++;
  flushSync();
  await vi.advanceTimersByTimeAsync(CHANGE_SETTLE_MS);
  expect(requests).toHaveLength(before + 1);
  return requests[before];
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
  init_transport({});
  serverAhead += 3_600_000;
  vi.useFakeTimers({
    toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval", "Date"],
  });
  vi.spyOn(window, "fetch").mockImplementation(openRequest);
});

afterEach(async () => {
  while (roots.length) roots.pop()!();
  await forgetOpenReads();
  roots.length = 0;
  requests.length = 0;
  kit.queries.clear();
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
  await requests[1].fail();
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
  expect(requests).toHaveLength(3);

  await requests[0].answer(at);

  expect(keptSummary()?.serverMills).toBe(at);
  inTime(errorMs());

  await requests[2].answer(served(Date.now()));
  inTime(errorMs());
});

it("dates a read that answers after a later one failed from its own ask", async () => {
  await start();
  await requests[0].answer(served(Date.now()));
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
  const slow = requests[0];
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
  await requests[1].answer(served(Date.now()));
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
  await requests[1].answer(served(Date.now()));
  expect(errorMs()).toBeGreaterThanOrEqual(SUMMARY_CHECK_MS);

  for (let waited = 0; waited <= SUMMARY_MAX_AGE_MS; waited += SUMMARY_CHECK_MS) {
    await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
    const request =
      requests.length > 2 + waited / SUMMARY_CHECK_MS ? requests.at(-1)! : await read();
    await request.answer(served(Date.now()));
  }

  inTime(errorMs());
});

it("takes the exact difference from the retry of a first load that failed", async () => {
  await start();
  await requests[0].fail();
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);

  await requests[1].answer(served(Date.now()));

  inTime(errorMs());
});

it("does not date an answer it already had from a read that a failure ended", async () => {
  getSummary().set({ serverMills: served(Date.now()) });
  await vi.advanceTimersByTimeAsync(10_000);
  await start();
  expect(requests).toHaveLength(1);
  await Promise.all([
    getSummary()
      .refresh()
      .catch(() => {}),
    requests[1].fail(),
  ]);

  expect(keptSummary()).toBeUndefined();
});

it("dates the answer to a read of `refreshAll` from when that started", async () => {
  await start();
  await requests[0].fail();
  void getSummary().refresh();
  await settle();
  const at = served(Date.now() + 100);
  await vi.advanceTimersByTimeAsync(SUMMARY_CHECK_MS);
  await read();

  await requests[1].answer(at);

  inTime(errorMs());
});

it("dates a read that was open while the store was not kept from its own ask", async () => {
  const end = await start();
  const at = served(Date.now() + 100);
  end();
  await vi.advanceTimersByTimeAsync(20_000);
  await start();

  await requests[0].answer(at);

  inTime(errorMs());
});
