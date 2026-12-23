import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";

import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { awaitFirstReads, setListRead } from "#lib/test-stubs/test-realtime-store.js";
import Harness from "./RecentEntriesCardHarness.test.svelte";

const FAILED = "Could not load the glucose readings.";

describe("RecentEntriesCard", () => {
  it("shows an error, not the empty state, when the first read of the readings failed", async () => {
    await render(Harness, { failed: true });

    await expect.element(page.getByRole("status")).toMatchTextContent(FAILED);
    expect(page.getByText("No recent entries").elements()).toHaveLength(0);
  });

  it("shows the empty state only once the first read lands with no reading", async () => {
    let store!: RealtimeStore;
    await render(Harness, {
      onstore: (s) => {
        store = s;
        awaitFirstReads(s);
      },
    });

    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText("No recent entries").elements()).toHaveLength(0);

    store.currentReadingLoaded = true;

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByRole("status", { name: "Loading" }).elements()).toHaveLength(0);
  });

  it("shows the empty state of the readings it was given while the store still waits", async () => {
    await render(Harness, { entries: [], onstore: awaitFirstReads });

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByRole("status", { name: "Loading" }).elements()).toHaveLength(0);
  });

  it("shows the empty state when the readings loaded with none", async () => {
    await render(Harness, {});

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByText(FAILED).elements()).toHaveLength(0);
  });

  it("shows the empty state of the readings it was given, whatever the store's read did", async () => {
    await render(Harness, { failed: true, entries: [] });

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByText(FAILED).elements()).toHaveLength(0);
  });

  describe("while the readings have a gap", () => {
    const NOTICE = "Could not load all data.";
    const held = (count: number) =>
      Array.from({ length: count }, (_, i) => ({
        _id: `reading-${i}`,
        type: "sgv",
        sgv: 100 + i,
        mills: Date.now() - (i + 1) * 5 * 60_000,
      }));

    it("says so beside the readings it lists, until a read covers the gap", async () => {
      let store!: RealtimeStore;
      await render(Harness, { failed: true, held: held(5), onstore: (s) => (store = s) });

      await expect.element(page.getByText(NOTICE)).toBeVisible();
      expect(page.getByRole("listitem").elements()).toHaveLength(5);

      setListRead(store, "glucose", "loaded");

      await vi.waitFor(() => expect(page.getByText(NOTICE).elements()).toHaveLength(0));
      expect(page.getByRole("listitem").elements()).toHaveLength(5);
    });

    it("says nothing when the gap ended before the oldest reading of a full list", async () => {
      await render(Harness, { failed: true, held: held(5), gapEndedMinutesAgo: 30 });

      await expect.element(page.getByRole("listitem").first()).toBeVisible();
      expect(page.getByText(NOTICE).elements()).toHaveLength(0);
    });

    it("says so for a list that is not full, whenever the gap ended", async () => {
      await render(Harness, { failed: true, held: held(4), gapEndedMinutesAgo: 30 });

      await expect.element(page.getByText(NOTICE)).toBeVisible();
    });

    it("shows an error, not the empty state, with no reading, whenever the gap ended", async () => {
      await render(Harness, { failed: true, gapEndedMinutesAgo: 25 * 60 });

      await expect.element(page.getByText(FAILED)).toBeVisible();
      expect(page.getByText("No recent entries").elements()).toHaveLength(0);
    });

    it("says nothing about the readings it was given", async () => {
      await render(Harness, { failed: true, entries: held(2) });

      await expect.element(page.getByRole("listitem").first()).toBeVisible();
      expect(page.getByText(NOTICE).elements()).toHaveLength(0);
    });
  });
});
