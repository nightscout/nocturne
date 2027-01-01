import { cdp } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { render } from "vitest-browser-svelte";
import HeldQueryHost from "#lib/test-stubs/HeldQueryHost.test-stub.svelte";
import { openRequests, router } from "#lib/test-stubs/kit-client.js";
import { remoteModule } from "#lib/test-stubs/kit-remote.js";
import { held } from "./held-query.svelte.js";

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

type Query = (arg: number) => { current: string | undefined };

let requests: ReturnType<typeof openRequests>;
let getNote: Query;

beforeEach(async () => {
  router.query_map.clear();
  requests = openRequests();
  ({ getNote } = (await remoteModule({ queries: ["getNote"] })) as unknown as { getNote: Query });
});
afterEach(() => vi.restoreAllMocks());

/** Kit evicts a query some tasks after the collection has run its finalizers. */
async function collectGarbage() {
  await cdp().send("HeapProfiler.collectGarbage");
  await new Promise((resolve) => setTimeout(resolve, 100));
}
const queries = () => [...router.query_map.values()].reduce((sum, { size }) => sum + size, 0);

it("keeps a query a derived reads until it is read no more, and then lets it go", async () => {
  let id = $state(1);
  const shown: (string | undefined)[] = [];
  const stop = $effect.root(() => {
    const note = $derived(held(getNote(id)).current);
    $effect(() => void shown.push(note));
  });
  flushSync();
  await vi.waitFor(() => expect(requests).toHaveLength(1));

  await collectGarbage();
  requests[0].answer("first");
  await vi.waitFor(() => expect(shown).toEqual([undefined, "first"]));

  id = 2;
  flushSync();
  await vi.waitFor(() => expect(requests).toHaveLength(2));
  await collectGarbage();
  expect(queries()).toBe(1);
  requests[1].answer("second");
  await vi.waitFor(() => expect(shown.at(-1)).toBe("second"));

  stop();
  await collectGarbage();
  expect(queries()).toBe(0);
});

/** Two batches that an `await` holds open each evaluate a derived in their own view. */
it("runs a derived again only for a change while awaits hold two batches open", async () => {
  // Without a throw the page hangs and the test does not fail.
  const RUN_LIMIT = 50;
  let runs = 0;
  const waiting = new Map<number, (text: string) => void>();
  const screen = await render(HeldQueryHost, {
    getNote,
    slow: (id: number) => new Promise<string>((resolve) => waiting.set(id, resolve)),
    onrun: () => {
      if (++runs > RUN_LIMIT) throw new Error("The derived runs without end");
    },
  });
  await vi.waitFor(() => expect(requests).toHaveLength(1));
  requests[0].answer("first");
  waiting.get(1)!("one");
  await expect.element(screen.getByTestId("note")).toHaveTextContent("first");

  for (const id of [2, 3]) {
    await screen.getByRole("button").click();
    await vi.waitFor(() => expect(waiting.has(id) && requests.length === id).toBe(true));
  }
  await new Promise((resolve) => setTimeout(resolve, 100));
  expect(runs).toBeLessThan(10);

  requests[2].answer("third");
  waiting.get(3)!("three");
  await expect.element(screen.getByTestId("slow")).toHaveTextContent("three");
  await expect.element(screen.getByTestId("note")).toHaveTextContent("third");
});
