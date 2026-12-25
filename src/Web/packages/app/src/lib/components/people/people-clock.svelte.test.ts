import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { OverviewRuleSet } from "@nocturne/api-client";
import { getOverview } from "#lib/api/generated/myTenants.generated.remote.js";
import { openRequests, router, type OpenRequest } from "#lib/test-stubs/kit-client.js";
import {
  freshServerClock,
  serverClockKnown,
  serverTime,
} from "#lib/test-stubs/fresh-server-clock.js";
import { overviewRequest, EMPTY_QUERY } from "./people-query.js";
import { PERSON_POLL_MS } from "./person.js";
import { followPeople } from "./people-overview.svelte.js";

vi.mock(
  "#lib/stores/server-clock.svelte.js",
  () => import("#lib/test-stubs/fresh-server-clock.js")
);
vi.mock(
  "#lib/websocket/websocket-client.svelte.js",
  () => import("./people-socket-fixture.svelte.js")
);
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/client/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).router
);
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/app/state/client.svelte.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).state
);
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/app/paths/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).paths
);
vi.mock("#lib/api/generated/myTenants.generated.remote.js", async () => {
  const { query } = await import(
    // @ts-expect-error -- Kit publishes no path to it
    "../../../../node_modules/@sveltejs/kit/src/runtime/client/remote-functions/query/index.js"
  );
  return { getOverview: query("people/getOverview") };
});

const MINUTE = 60_000;
const everyone = { tab: { kind: "everyone" }, query: EMPTY_QUERY } as const;
const realTimeout = globalThis.setTimeout.bind(globalThis);
const roots: Array<() => void> = [];
let opened: OpenRequest[];

/** Lets what Kit and the page do with an answer run to its end. */
async function settle() {
  await new Promise((resolve) => realTimeout(resolve, 5));
  await vi.advanceTimersByTimeAsync(1);
}

async function answer(index: number, serverMills: number) {
  opened[index].answer({ tenants: [], serverMills });
  await settle();
}

async function follow(read: Parameters<typeof followPeople>[0] = () => everyone) {
  roots.push(
    $effect.root(() => {
      const people = followPeople(read, () => {}, OverviewRuleSet.Fixed);
      $effect(() => void people.query?.current);
    })
  );
  flushSync();
  await settle();
}

/** How far the page takes the server's clock to be ahead. */
const ahead = () => serverTime(Date.now()) - Date.now();

describe("the server's clock on the People pages", () => {
  beforeEach(async () => {
    vi.useFakeTimers({
      toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval", "Date"],
    });
    await freshServerClock();
    opened = openRequests();
  });
  afterEach(() => {
    for (const end of roots.splice(0)) end();
    router.query_map.clear();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it.each([10, -15])("is known from the first answer, %d minutes ahead", async (minutes) => {
    await follow();
    expect(opened).toHaveLength(1);
    expect(serverClockKnown()).toBe(false);

    await answer(0, Date.now() + minutes * MINUTE);

    expect(Math.abs(ahead() - minutes * MINUTE)).toBeLessThan(1_000);
    expect(opened).toHaveLength(1);
  });

  it("counts a slow first answer as older, never as newer", async () => {
    await follow();
    await vi.advanceTimersByTimeAsync(20_000);

    await answer(0, Date.now());

    expect(ahead()).toBeGreaterThanOrEqual(20_000);
  });

  it("follows a device clock that is set while the page is open", async () => {
    await follow();
    await answer(0, Date.now());
    const served = Date.now();
    vi.setSystemTime(served - 10 * MINUTE);

    await vi.advanceTimersByTimeAsync(PERSON_POLL_MS);
    expect(opened).toHaveLength(2);
    await answer(1, Date.now() + 10 * MINUTE);

    expect(Math.abs(ahead() - 10 * MINUTE)).toBeLessThan(1_000);
  });

  it("keeps the difference when a later read that fails ends an open one", async () => {
    await follow();
    await answer(0, Date.now());
    await vi.advanceTimersByTimeAsync(2 * PERSON_POLL_MS);
    expect(opened).toHaveLength(3);

    opened[2].fail();
    await settle();

    expect(Math.abs(ahead())).toBeLessThan(1_000);
  });

  it("dates the answer to a new filter from its own ask when the first read failed", async () => {
    let search = $state("");
    await follow(() => ({ ...everyone, query: { ...EMPTY_QUERY, search } }));
    opened[0].fail();
    await settle();
    await vi.advanceTimersByTimeAsync(PERSON_POLL_MS / 2);

    search = "ann";
    flushSync();
    await settle();
    expect(opened).toHaveLength(2);
    await answer(1, Date.now());

    expect(Math.abs(ahead())).toBeLessThan(1_000);
  });

  it("asks once more when the first answer was already there", async () => {
    const holder = $effect.root(() => {
      const held = getOverview(
        overviewRequest(everyone.tab, everyone.query, OverviewRuleSet.Fixed, false)
      );
      $effect(() => void held.current);
    });
    roots.push(holder);
    flushSync();
    await settle();
    await answer(0, Date.now() + 10 * MINUTE);
    await vi.advanceTimersByTimeAsync(5 * MINUTE);

    await follow();
    expect(serverClockKnown()).toBe(false);
    expect(opened).toHaveLength(2);
    await answer(1, Date.now() + 10 * MINUTE);

    expect(Math.abs(ahead() - 10 * MINUTE)).toBeLessThan(1_000);
    expect(opened).toHaveLength(2);
  });
});
