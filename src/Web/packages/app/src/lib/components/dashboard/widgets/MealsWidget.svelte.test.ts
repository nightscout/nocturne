import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";

import Harness from "./MealsWidgetHarness.test.svelte";

describe("MealsWidget", () => {
  it("shows an error, not the empty state, when the first read of the carbs failed", async () => {
    await render(Harness, { failed: true });

    await expect
      .element(page.getByText("Could not load the recent meals. Reload the page to try again."))
      .toBeVisible();
    expect(page.getByText("No recent meals").elements()).toHaveLength(0);
  });

  it("totals every meal in the window and shows three badges", async () => {
    await render(Harness, { grams: [10, 10, 10, 10, 10] });

    await expect.element(page.getByText("50g", { exact: true })).toBeVisible();
    await expect.element(page.getByText("5 meals")).toBeVisible();
    expect(page.getByText("10g", { exact: true }).elements()).toHaveLength(3);
  });

  it("keeps a tenth of a gram in the total, as the badges do", async () => {
    await render(Harness, { grams: [7.5, 0.1, 0.2] });

    await expect.element(page.getByText("7.8g", { exact: true })).toBeVisible();
  });

  it("shows the empty state when the carbs loaded with none", async () => {
    await render(Harness, {});

    await expect.element(page.getByText("No recent meals")).toBeVisible();
    expect(
      page.getByText("Could not load the recent meals. Reload the page to try again.").elements()
    ).toHaveLength(0);
  });
});
