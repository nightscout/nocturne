import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as appPage } from "$app/state";
import { remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { ARRIVAL_LIMIT_MS } from "#lib/utils/served-with-document.js";
import { openingKey, type PageOpening } from "./opening.js";
import Harness from "./DocumentAnswersHarness.test.svelte";

const ARG = { from: "2026-02-01", to: "2026-02-14" };
const asked = vi.fn(() => "asked");

const brings = (answer: Promise<unknown>, change: Partial<PageOpening> = {}): PageOpening => ({
  servedAt: Date.now(),
  answers: { [openingKey("read", ARG)]: answer },
  ...change,
});

async function open(opening: PageOpening | null, arg: object | null = ARG) {
  appPage.data.opening = opening;
  // One query for one argument, as the framework caches it.
  const cached = remoteQuery(asked, { refresh: () => {} });
  return render(Harness, { props: { query: () => cached, arg } });
}

const shown = () => page.getByTestId("shown");

beforeEach(() => {
  asked.mockClear();
  return () => {
    vi.useRealTimers();
    delete appPage.data.opening;
  };
});

describe("the answers a document brings", () => {
  it("are loading until they arrive, and then the query's own", async () => {
    let arrive!: (value: string) => void;
    await open(brings(new Promise((resolve) => (arrive = resolve))));
    await expect.element(shown()).toMatchTextContent("loading");

    arrive("sent");

    await expect.element(shown()).toMatchTextContent("sent");
    expect(asked).not.toHaveBeenCalled();
  });

  it("are read again on a refresh, whether or not they have arrived", async () => {
    let arrive!: (value: string) => void;
    await open(brings(new Promise((resolve) => (arrive = resolve))));
    await page.getByRole("button", { name: "Refresh" }).click();
    await expect.element(shown()).toMatchTextContent("asked");

    arrive("sent");
    await new Promise((resolve) => setTimeout(resolve, 20));

    await expect.element(shown()).toMatchTextContent("asked");
  });

  it("are used by the first page only", async () => {
    const opening = brings(Promise.resolve("sent"));
    const first = await open(opening);
    await expect.element(shown()).toMatchTextContent("sent");
    await first.unmount();

    await open(opening);

    await expect.element(shown()).toMatchTextContent("asked");
  });

  it("are not used for a range the page comes to later", async () => {
    const view = await open(brings(Promise.resolve("sent")), { from: "x" });
    await expect.element(shown()).toMatchTextContent("asked");

    await view.rerender({ arg: ARG });
    await new Promise((resolve) => setTimeout(resolve, 20));

    await expect.element(shown()).toMatchTextContent("asked");
  });

  it("are not used by a page that first asks long after it opened", async () => {
    vi.useFakeTimers({ toFake: ["Date"] });
    const view = await open(brings(Promise.resolve("sent")), null);

    vi.setSystemTime(Date.now() + 3_600_000);
    await view.rerender({ arg: ARG });

    await expect.element(shown()).toMatchTextContent("asked");
  });

  it.each<[string, () => PageOpening | null, object?]>([
    ["the server could not read it", () => brings(Promise.resolve(null))],
    ["the document is an old one", () => brings(Promise.resolve("sent"), { servedAt: 0 })],
    ["the document brings none", () => null],
    ["the page asks for another range", () => brings(Promise.resolve("sent")), { from: "x" }],
  ])("leave the page to ask when %s", async (_, opening, arg) => {
    await open(opening(), arg);

    await expect.element(shown()).toMatchTextContent("asked");
  });

  it("leave the page to ask when the document brings the server's failure", async () => {
    const failing = remoteQueryError<string>(new Error("down"));
    vi.spyOn(failing, "refresh");
    appPage.data.opening = brings(Promise.resolve(null));
    await render(Harness, { props: { query: () => failing, arg: ARG } });

    await vi.waitFor(() => expect(failing.refresh).toHaveBeenCalledOnce());
  });

  it("leave the page to ask when the document was cut off", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    await open(brings(new Promise(() => {})));
    await vi.advanceTimersByTimeAsync(ARRIVAL_LIMIT_MS + 100);
    vi.useRealTimers();

    await expect.element(shown()).toMatchTextContent("asked");
  });
});
