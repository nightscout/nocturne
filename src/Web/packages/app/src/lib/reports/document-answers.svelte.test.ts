import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as appPage } from "$app/state";
import {
  openRequests,
  refreshEveryQuery,
  router,
  type OpenRequest,
} from "#lib/test-stubs/kit-client.js";
import { ARRIVAL_LIMIT_MS } from "#lib/utils/served-with-document.js";
import { openDocument, silentPulse } from "#lib/test-utils/document-pulse.js";
import { openingKey, type PageOpening } from "./opening.js";
import Harness from "./DocumentAnswersHarness.test.svelte";
// @ts-expect-error -- Kit publishes no path to it
import { query as kitQuery } from "../../../node_modules/@sveltejs/kit/src/runtime/client/remote-functions/query/index.js";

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

const ARG = { from: "2026-02-01", to: "2026-02-14" };
const read = kitQuery("reports/read");
let requests: OpenRequest[];

const brings = (answer: Promise<unknown>, change: Partial<PageOpening> = {}): PageOpening => ({
  servedAt: Date.now(),
  answers: { [openingKey("read", ARG)]: answer },
  pulse: silentPulse,
  ...change,
});

async function open(opening: PageOpening | null, arg: object | null = ARG) {
  appPage.data.opening = opening;
  return render(Harness, { props: { query: () => read(), arg } });
}

/** Opens the page with an answer on its way, and gives what lands it. */
async function openWaiting() {
  let arrive!: (value: string | null) => void;
  const view = await open(brings(new Promise((resolve) => (arrive = resolve))));
  await settle();
  await expect.element(shown()).toMatchTextContent("loading");
  return { view, arrive };
}

const shown = () => page.getByTestId("shown");
const settle = () => new Promise((resolve) => setTimeout(resolve, 20));

/** Expects the page to have asked by itself, and shows that it does with the answer. */
async function expectAsked() {
  await vi.waitFor(() => expect(requests).toHaveLength(1));
  requests[0].answer("asked");
  await expect.element(shown()).toMatchTextContent("asked");
}

beforeEach(() => {
  requests = openRequests();
  return () => {
    vi.useRealTimers();
    vi.restoreAllMocks();
    router.query_map.clear();
    delete appPage.data.opening;
  };
});

describe("the answers a document brings", () => {
  it("are loading until they arrive, and then the query's own", async () => {
    const { arrive } = await openWaiting();

    arrive("sent");

    await expect.element(shown()).toMatchTextContent("sent");
    expect(read().current).toBe("sent");
    expect(requests).toHaveLength(0);
  });

  it("are read again on a refresh, whether or not they have arrived", async () => {
    const { arrive } = await openWaiting();
    await page.getByRole("button", { name: "Refresh" }).click();
    arrive("sent");

    await expectAsked();
  });

  it("are dropped when they arrive during a later read", async () => {
    const { arrive } = await openWaiting();

    refreshEveryQuery();
    arrive("sent");
    await settle();

    await expect.element(shown()).toMatchTextContent("loading");
    await expectAsked();
  });

  it("are dropped when they arrive after a later read was answered", async () => {
    const { arrive } = await openWaiting();
    refreshEveryQuery();
    await expectAsked();

    arrive("sent");
    await settle();

    await expect.element(shown()).toMatchTextContent("asked");
  });

  it("do not hide that a later read failed", async () => {
    const { arrive } = await openWaiting();
    refreshEveryQuery();
    requests[0].fail();
    await settle();

    arrive("sent");
    await settle();

    expect(read().error).toMatchObject({ status: 500 });
    await expect.element(shown()).not.toMatchTextContent("sent");
  });

  it("are dropped when the query was given a value", async () => {
    const { arrive } = await openWaiting();
    read().set("given");
    // Checked at once: the wait for the answer ends by itself later.
    await settle();
    expect(shown().element().textContent).toBe("given");

    arrive("sent");
    await settle();

    await expect.element(shown()).toMatchTextContent("given");
  });

  it("are left out when the query has a value already", async () => {
    read().set("given");

    await open(brings(Promise.resolve("sent")));

    await expect.element(shown()).toMatchTextContent("given");
    await settle();
    expect(read().current).toBe("given");
  });

  it("are waited for by a page that opens before they arrive", async () => {
    const { view, arrive } = await openWaiting();
    await view.unmount();
    await open(null);
    await settle();
    await expect.element(shown()).toMatchTextContent("loading");

    arrive("sent");

    await expect.element(shown()).toMatchTextContent("sent");
    expect(requests).toHaveLength(0);
  });

  it("are used by the first page only", async () => {
    const opening = brings(Promise.resolve("sent"));
    const first = await open(opening);
    await expect.element(shown()).toMatchTextContent("sent");
    await first.unmount();
    router.query_map.clear();

    await open(opening);

    await expectAsked();
  });

  it("are not used for a range the page comes to later", async () => {
    const view = await open(brings(Promise.resolve("sent")), { from: "x" });
    await expectAsked();

    await view.rerender({ arg: ARG });
    await settle();

    await expect.element(shown()).toMatchTextContent("asked");
  });

  it("are not used by a page that first asks long after it opened", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    const view = await open(brings(Promise.resolve("sent")), null);

    vi.setSystemTime(Date.now() + 3_600_000);
    await view.rerender({ arg: ARG });

    await expectAsked();
  });

  it.each<[string, () => PageOpening | null, object?]>([
    ["the server could not read it", () => brings(Promise.resolve(null))],
    ["the document is an old one", () => brings(Promise.resolve("sent"), { servedAt: 0 })],
    ["the document brings none", () => null],
    ["the page asks for another range", () => brings(Promise.resolve("sent")), { from: "x" }],
  ])("leave the page to ask when %s", async (_, opening, arg) => {
    await open(opening(), arg);

    await expectAsked();
  });

  it("leave the page to ask when the document brings the server's failure", async () => {
    Object.assign(router.query_responses, {
      "reports/read/": { e: { status: 500, message: "down" } },
    });

    await open(brings(Promise.resolve(null)));

    await expectAsked();
  });

  it("are waited for as long as the server says that it still reads them", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    const { pulse, outlastLimit } = openDocument();
    let arrive!: (value: string) => void;
    await open(brings(new Promise((resolve) => (arrive = resolve)), { pulse }));
    await outlastLimit();
    vi.useRealTimers();
    expect(requests).toHaveLength(0);

    arrive("sent");

    await expect.element(shown()).toMatchTextContent("sent");
    expect(requests).toHaveLength(0);
  });

  it("leave the page to ask when the document was cut off", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    await open(brings(new Promise(() => {})));
    await vi.advanceTimersByTimeAsync(ARRIVAL_LIMIT_MS + 100);
    vi.useRealTimers();

    await expectAsked();
  });
});
