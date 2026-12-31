import { cdp } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { openRequests, router } from "#lib/test-stubs/kit-client.js";
import { remoteModule } from "#lib/test-stubs/kit-remote.js";
import { held } from "./held-query.js";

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
