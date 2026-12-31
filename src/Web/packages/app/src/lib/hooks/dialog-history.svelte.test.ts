import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import { flushSync } from "svelte";

vi.mock("$app/state", async () => {
  const fake = await import("./dialog-history.test-fake.svelte");
  return { page: fake.page };
});
vi.mock("$app/navigation", async (importOriginal) => {
  const fake = await import("./dialog-history.test-fake.svelte");
  return {
    ...(await importOriginal<typeof import("$app/navigation")>()),
    pushState: fake.pushState,
    replaceState: fake.replaceState,
  };
});

import { shownAddress } from "#lib/navigation/shown-address.js";
import * as fake from "./dialog-history.test-fake.svelte";
import { useDialogHistory, type DialogHistoryOptions } from "./dialog-history.svelte";

const cleanups: (() => void)[] = [];

beforeEach(() => {
  fake.reset();
  vi.spyOn(history, "back").mockImplementation(() => fake.back());
});

afterEach(() => {
  cleanups.splice(0).forEach((cleanup) => cleanup());
  vi.restoreAllMocks();
});

/** Lets the fake's pending pushes and pops land, and the effects they wake run. */
async function settle(): Promise<void> {
  await new Promise((resolve) => setTimeout(resolve, 10));
  flushSync();
}

function dialog(initiallyOpen: boolean, options?: DialogHistoryOptions) {
  const state = $state({ open: initiallyOpen });
  const close = vi.fn(() => {
    state.open = false;
  });
  cleanups.push(
    $effect.root(() => {
      useDialogHistory(() => state.open, close, options);
    })
  );
  flushSync();
  return {
    close,
    get open() {
      return state.open;
    },
    set open(value: boolean) {
      state.open = value;
      flushSync();
    },
  };
}

const KINDS: { kind: string; options?: DialogHistoryOptions }[] = [
  { kind: "a state flag" },
  { kind: "a param", options: { param: { name: "edit", value: () => "bolus:1" } } },
];

describe("useDialogHistory", () => {
  it("stays open when it mounts open, before its pushed state lands", async () => {
    const d = dialog(true);
    await settle();

    expect(d.close).not.toHaveBeenCalled();
    expect(d.open).toBe(true);
  });

  it("closes on back", async () => {
    const d = dialog(true);
    await settle();

    history.back();
    await settle();

    expect(d.close).toHaveBeenCalledOnce();
  });

  it.each(KINDS)(
    "closes on a second back when the first was refused, with $kind",
    async ({ options }) => {
      const d = dialog(true, options);
      await settle();
      d.close.mockImplementationOnce(() => {});

      history.back();
      await settle();
      expect(d.open).toBe(true);

      history.back();
      await settle();
      expect(d.close).toHaveBeenCalledTimes(2);
      expect(d.open).toBe(false);
    }
  );

  it("pops its entry when closed another way", async () => {
    const d = dialog(true);
    await settle();

    d.open = false;
    await settle();

    expect(history.back).toHaveBeenCalledOnce();
    expect(d.close).not.toHaveBeenCalled();
  });

  it("closes on back when opened from a param already in the URL", async () => {
    fake.reset("http://localhost/?edit=bolus:1");
    const d = dialog(false, { param: { name: "edit", value: () => "bolus:1" } });
    d.open = true;
    await settle();

    fake.replaceState("http://localhost/", {});
    await settle();

    expect(d.close).toHaveBeenCalledOnce();
  });

  it.each(KINDS)(
    "stays open when reopened before the last close was popped, then closes on back, with $kind",
    async ({ options }) => {
      const d = dialog(true, options);
      await settle();

      d.open = false;
      d.open = true;
      await settle();
      expect(d.close).not.toHaveBeenCalled();
      expect(d.open).toBe(true);

      history.back();
      await settle();

      expect(d.close).toHaveBeenCalledOnce();
    }
  );

  describe("with a param", () => {
    const param = { name: "edit", value: () => "bolus:1" };
    const shown = () => shownAddress().search;

    it("closes on back, and takes the param off the address", async () => {
      const d = dialog(true, { param });
      await settle();
      expect(shown()).toBe("?edit=bolus%3A1");

      history.back();
      await settle();

      expect(d.close).toHaveBeenCalledOnce();
      expect(shown()).toBe("");
    });

    it("pops its entry each time it is closed another way", async () => {
      const d = dialog(false, { param });
      for (const times of [1, 2]) {
        d.open = true;
        await settle();
        expect(shown()).toBe("?edit=bolus%3A1");

        d.open = false;
        await settle();
        expect(history.back).toHaveBeenCalledTimes(times);
        expect(shown()).toBe("");
      }
    });

    it("keeps what a shallow rewrite put in the address", async () => {
      fake.replaceState("?category=carbs", {});
      await settle();
      const d = dialog(true, { param });
      await settle();

      expect(shown()).toBe("?category=carbs&edit=bolus%3A1");
      d.open = false;
      await settle();
      expect(shown()).toBe("?category=carbs");
    });

    it("adds an entry for the next dialog after it closed one that a link opened", async () => {
      fake.reset("http://localhost/?edit=bolus:1&category=carbs");
      const d = dialog(true, { param });
      d.open = false;
      await settle();
      expect(shown()).toBe("?category=carbs");
      expect(history.back).not.toHaveBeenCalled();

      fake.reloadData();
      d.open = true;
      await settle();
      history.back();
      await settle();

      expect(d.close).toHaveBeenCalledOnce();
      expect(shown()).toBe("?category=carbs");
    });
  });
});
