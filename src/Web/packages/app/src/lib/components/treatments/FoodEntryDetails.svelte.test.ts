import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import FoodEntryDetails from "./FoodEntryDetails.svelte";

describe("FoodEntryDetails", () => {
  it.each([
    [-15, "2 portions • 30g carbs • -15 min"],
    [15, "2 portions • 30g carbs • +15 min"],
    [0, "2 portions • 30g carbs"],
  ])("shows a food eaten %s minutes after the meal", async (timeOffsetMinutes, text) => {
    await render(FoodEntryDetails, { food: { portions: 2, carbs: 30, timeOffsetMinutes } });

    await expect.element(page.getByText(text, { exact: true })).toBeVisible();
  });

  it("says that carbs are unknown in place of 0 g", async () => {
    await render(FoodEntryDetails, { food: { note: "Soup", carbs: 0, carbsUnknown: true } });

    await expect.element(page.getByText("Carbs unknown", { exact: true })).toBeVisible();
  });

  it("shows a real 0 g", async () => {
    await render(FoodEntryDetails, { food: { foodName: "Water", carbs: 0, note: "cold" } });

    await expect.element(page.getByText("0g carbs • cold", { exact: true })).toBeVisible();
  });
});
