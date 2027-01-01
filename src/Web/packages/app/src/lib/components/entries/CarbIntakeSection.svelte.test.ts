import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const toast = { _id: "f1", type: "food", name: "Toast", carbs: 15, portion: 1, unit: "slice" };
vi.mock("#lib/api/generated/foods.generated.remote.js", () => ({
  getFoods: () => remoteQuery(() => [toast]),
  getFavorites: () => remoteQuery(() => []),
  getRecentFoods: () => remoteQuery(() => [toast]),
  createFood: vi.fn(),
  updateFood: vi.fn(),
  addFavorite: vi.fn(),
  removeFavorite: vi.fn(),
}));
vi.mock("#lib/api/generated/nutritions.generated.remote.js", () => ({
  getCarbIntakeFoods: vi.fn(),
  addCarbIntakeFood: vi.fn(),
  deleteCarbIntakeFood: vi.fn(),
  updateCarbIntakeFood: vi.fn(),
}));

import CarbIntakeSection from "./CarbIntakeSection.svelte";

describe("CarbIntakeSection", () => {
  it("counts a food that was added by portions", async () => {
    await render(CarbIntakeSection, { carbIntake: { carbs: 40 } });

    await page.getByRole("button", { name: "Add a food to this carb entry" }).click();
    await page.getByRole("option", { name: /Toast/ }).click();
    await page.getByRole("dialog").getByRole("button", { name: "Add food" }).click();

    await expect.element(page.getByText("15g carbs")).toBeVisible();
    await expect.element(page.getByText("Attributed 15g")).toBeVisible();
    await expect.element(page.getByText("Unspecified 25g")).toBeVisible();

    await page.getByRole("button", { name: "Remove Toast" }).click();
    await expect.element(page.getByText("15g carbs")).not.toBeInTheDocument();
  });
});
