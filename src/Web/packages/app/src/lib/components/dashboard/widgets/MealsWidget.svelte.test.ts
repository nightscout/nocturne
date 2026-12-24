import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";

import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { setListRead } from "#lib/test-stubs/test-realtime-store.js";
import Harness from "./MealsWidgetHarness.test.svelte";

describe("MealsWidget", () => {
  it("shows an error, not the empty state, when the first read of the carbs failed", async () => {
    render(Harness, { failed: true });

    await expect.element(page.getByText("Could not load the recent meals.")).toBeVisible();
    expect(page.getByText("No recent meals").elements()).toHaveLength(0);
  });

  it("says the meals are not available, not that there are none, when they are not shared", async () => {
    render(Harness, { refused: true });

    await expect.element(page.getByText("Not available with your access")).toBeVisible();
    expect(page.getByText("No recent meals").elements()).toHaveLength(0);
  });

  it("totals every meal in the window and shows three badges", async () => {
    render(Harness, { grams: [10, 10, 10, 10, 10] });

    await expect.element(page.getByText("50g", { exact: true })).toBeVisible();
    await expect.element(page.getByText("5 meals")).toBeVisible();
    expect(page.getByText("10g", { exact: true }).elements()).toHaveLength(3);
  });

  it("keeps a tenth of a gram in the total, as the badges do", async () => {
    render(Harness, { grams: [7.5, 0.1, 0.2] });

    await expect.element(page.getByText("7.8g", { exact: true })).toBeVisible();
  });

  describe("while the carbs have a gap", () => {
    const NOTICE = "Could not load all data.";

    it("shows no total, count or last meal, until a read covers the gap", async () => {
      let store!: RealtimeStore;
      render(Harness, { failed: true, grams: [10, 20], onstore: (s) => (store = s) });

      await expect.element(page.getByText(NOTICE)).toBeVisible();
      await expect.element(page.getByText("---g", { exact: true })).toBeVisible();
      await expect.element(page.getByText("Last: ---")).toBeVisible();
      expect(page.getByText("30g", { exact: true }).elements()).toHaveLength(0);
      expect(page.getByText("2 meals").elements()).toHaveLength(0);
      expect(page.getByText("10g", { exact: true }).elements()).toHaveLength(1);

      setListRead(store, "carbIntakes", "loaded");

      await expect.element(page.getByText("30g", { exact: true })).toBeVisible();
      await expect.element(page.getByText("2 meals")).toBeVisible();
      expect(page.getByText(NOTICE).elements()).toHaveLength(0);
      expect(page.getByText("Last: ---").elements()).toHaveLength(0);
    });

    it.each([
      ["has no known end", undefined],
      ["ended before the hours it covers", 7 * 60],
    ])("shows an error, not the empty state, with no meal and a gap that %s", async (_n, ended) => {
      render(Harness, { failed: true, gapEndedMinutesAgo: ended });

      await expect.element(page.getByText("Could not load the recent meals.")).toBeVisible();
      expect(page.getByText("No recent meals").elements()).toHaveLength(0);
    });

    it("shows the last meal when the gap ended before it", async () => {
      render(Harness, { failed: true, grams: [10], gapEndedMinutesAgo: 60 });

      await expect.element(page.getByText(NOTICE)).toBeVisible();
      await expect.element(page.getByText(/Last: \d/)).toBeVisible();
    });

    it("shows the total when the gap ended before the hours it covers", async () => {
      render(Harness, { failed: true, grams: [10, 20], gapEndedMinutesAgo: 7 * 60 });

      await expect.element(page.getByText("30g", { exact: true })).toBeVisible();
      expect(page.getByText(NOTICE).elements()).toHaveLength(0);
    });
  });

  it("shows the empty state when the carbs loaded with none", async () => {
    render(Harness, {});

    await expect.element(page.getByText("No recent meals")).toBeVisible();
    expect(page.getByText("Could not load the recent meals.").elements()).toHaveLength(0);
  });
});
