import { afterEach, describe, expect, it } from "vitest";
import { render } from "svelte/server";
import Harness from "./realtime-store-hydration-harness.svelte";
import type { RealtimeStore } from "./realtime-store.svelte";

let store: RealtimeStore | undefined;

afterEach(() => {
  store?.destroy();
  store = undefined;
});

describe("the realtime store in a server render", () => {
  it("is created, and the page renders with no reading", () => {
    const { body } = render(Harness, {
      props: { markup: "", onstore: (s: RealtimeStore) => (store = s) },
    });

    expect(store).toBeDefined();
    expect(body).toContain('<p data-testid="current-bg">0</p>');
  });
});
