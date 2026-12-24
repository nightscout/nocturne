import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import FoodEntryDetails from "./FoodEntryDetails.svelte";

describe("FoodEntryDetails", () => {
  it("says that carbs are unknown in place of 0 g", async () => {
    await render(FoodEntryDetails, { food: { note: "Soup", carbs: 0, carbsUnknown: true } });

    await expect.element(page.getByText("Carbs unknown", { exact: true })).toBeVisible();
  });

  it("shows a real 0 g", async () => {
    await render(FoodEntryDetails, { food: { foodName: "Water", carbs: 0, note: "cold" } });

    await expect.element(page.getByText("0g carbs • cold", { exact: true })).toBeVisible();
  });
});
