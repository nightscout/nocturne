import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  answerRemotes,
  answers,
  refreshedBy,
  remoteModule,
  sent,
} from "#lib/test-stubs/kit-remote.js";
import Harness from "./RetainQueryHarness.test.svelte";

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

const { getThing, setThing } = (await remoteModule({
  queries: ["getThing"],
  commands: ["setThing"],
})) as unknown as {
  getThing: (id: string) => { current: string | undefined };
  setThing: (arg: object) => Promise<unknown>;
};

/** Kit evicts a query some tasks after the collection has run its finalizers. */
async function collectGarbage() {
  for (let i = 0; i < 2; i++) {
    await cdp().send("HeapProfiler.collectGarbage");
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
}

const shownThing = page.getByRole("status");
const asked = () => sent.filter((name) => name === "getThing").length;
let remotes: ReturnType<typeof answerRemotes>;

beforeEach(() => {
  remotes = answerRemotes();
  answers.getThing = "first";
  answers.setThing = null;
  refreshedBy.setThing = ["getThing"];
});
afterEach(() => {
  remotes.stop();
  delete refreshedBy.setThing;
});

async function shownFirst(retain: boolean) {
  const screen = await render(Harness, { getThing, id: "a", retain });
  await expect.element(shownThing).toHaveTextContent("first");
  return screen;
}

describe("a query in a derived that the page hides", () => {
  it("takes the refresh a command brings, without retainQuery", async () => {
    const screen = await shownFirst(false);
    await screen.rerender({ shown: false });
    await collectGarbage();

    answers.getThing = "second";
    await setThing({});
    await collectGarbage();
    await screen.rerender({ shown: true });

    await expect.element(shownThing).toHaveTextContent("second");
    expect(asked()).toBe(1);
    expect(remotes.errors).toEqual([]);
  });

  it("reads the answer of its new argument, without retainQuery", async () => {
    const screen = await shownFirst(false);
    await screen.rerender({ shown: false, id: "b" });
    await collectGarbage();

    answers.getThing = "second";
    await screen.rerender({ shown: true });

    await expect.element(shownThing).toHaveTextContent("second");
    expect(asked()).toBe(2);
  });
});

describe("a query the page does not show yet", () => {
  it.each([true, false])("retained %s: is asked when it is shown, not before", async (retain) => {
    const screen = await render(Harness, { getThing, id: "a", shown: false, retain });
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(asked()).toBe(0);

    await screen.rerender({ shown: true });

    await expect.element(shownThing).toHaveTextContent("first");
    expect(asked()).toBe(1);
  });
});

describe("a query whose condition ends while the page hides it", () => {
  it.each([
    [true, "second", 2],
    [false, "first", 1],
  ])("retained %s: shows the %s answer when it comes back", async (retain, text, requests) => {
    const screen = await shownFirst(retain);
    await screen.rerender({ shown: false });
    await screen.rerender({ wanted: false });
    await collectGarbage();

    answers.getThing = "second";
    await screen.rerender({ shown: true, wanted: true });

    await expect.element(shownThing).toHaveTextContent(text);
    expect(asked()).toBe(requests);
  });
});
