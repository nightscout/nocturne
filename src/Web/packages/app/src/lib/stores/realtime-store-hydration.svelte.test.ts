import { flushSync, hydrate, unmount } from "svelte";
import { afterEach, describe, expect, it } from "vitest";
import Harness from "./realtime-store-hydration-harness.svelte";
import type { RealtimeStore } from "./realtime-store.svelte";
import type { Entry } from "@nocturne/api-client";

/** The plot snapshot's top level as the server renders it since ChartSummary sits beside the chart. */
const SNAPSHOT_WITH_EMPTY_COMMENT =
  '<!--[--><span class="sr-only">Line chart</span><!----> <div class="chart"><svg></svg></div><!--]-->';
/** The same markup without the empty comment that ends an {@html} block. */
const SNAPSHOT_WITHOUT_EMPTY_COMMENT =
  '<!--[--><span class="sr-only">Line chart</span> <div class="chart"><svg></svg></div><!--]-->';

/** What the server sends for the harness: no reading yet, so 0, and the snapshot in {@html}. */
const serverMarkup = (snapshot: string) =>
  `<!--[--><p data-testid="current-bg">0</p> <div><!---->${snapshot}<!----></div><!--]-->`;

const reading = (mgdl: number): Entry => ({ type: "sgv", sgv: mgdl, mills: Date.now() }) as Entry;

let target: HTMLElement | undefined;
let app: ReturnType<typeof hydrate> | undefined;
let store: RealtimeStore | undefined;

afterEach(() => {
  if (app) unmount(app);
  store?.destroy();
  target?.remove();
  app = store = target = undefined;
});

function hydrateWith(snapshot: string): HTMLElement {
  target = document.createElement("div");
  target.insertAdjacentHTML("afterbegin", serverMarkup(snapshot));
  document.body.append(target);
  app = hydrate(Harness, {
    target,
    props: { markup: snapshot, onstore: (s: RealtimeStore) => (store = s) },
  });
  flushSync();
  return target;
}

describe("the realtime store after the dashboard's first paint", () => {
  it("shows a reading that arrives after a clean hydration", () => {
    const page = hydrateWith(SNAPSHOT_WITHOUT_EMPTY_COMMENT);

    store!.entries = [reading(123)];
    flushSync();

    expect(page.querySelector('[data-testid="current-bg"]')?.textContent).toBe("123");
  });

  it("shows a reading that arrives after the plot snapshot fails hydration", () => {
    const page = hydrateWith(SNAPSHOT_WITH_EMPTY_COMMENT);

    store!.entries = [reading(123)];
    flushSync();

    expect(page.querySelector('[data-testid="current-bg"]')?.textContent).toBe("123");
  });
});
