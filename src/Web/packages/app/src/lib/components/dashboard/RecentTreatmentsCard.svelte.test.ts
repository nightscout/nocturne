import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";

import Harness from "./RecentTreatmentsCardHarness.test.svelte";

const FAILED = "Could not load the recent entries. Reload the page to try again.";

describe("RecentTreatmentsCard", () => {
  it("loads the entry dialog when a treatment row is first clicked", async () => {
    await render(Harness, {
      entries: [{ kind: "carbs", data: { id: "carb-1", mills: Date.now() - 60_000, carbs: 30 } }],
    });

    const dialog = page.getByRole("dialog");
    expect(dialog.elements()).toHaveLength(0);

    await page.getByRole("button", { name: /Carbs/ }).click();

    await expect.element(dialog.getByText("Edit entry")).toBeVisible();
  });

  it.each(["boluses", "carbIntakes", "bgChecks", "notes", "deviceEvents"] as const)(
    "shows an error, not the empty state, when the first read of the %s failed",
    async (failed) => {
      await render(Harness, { failed });

      await expect.element(page.getByText(FAILED)).toBeVisible();
      expect(page.getByText("No recent entries").elements()).toHaveLength(0);
    }
  );

  it("shows the empty state when the records loaded with none", async () => {
    await render(Harness, {});

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByText(FAILED).elements()).toHaveLength(0);
  });

  it("lists the entries it is given even when the store's read failed", async () => {
    await render(Harness, {
      failed: "carbIntakes",
      entries: [{ kind: "carbs", data: { id: "carb-1", mills: Date.now() - 60_000, carbs: 30 } }],
    });

    await expect.element(page.getByRole("button", { name: /Carbs/ })).toBeVisible();
    expect(page.getByText(FAILED).elements()).toHaveLength(0);
  });
});
