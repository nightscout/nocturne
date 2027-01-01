import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, it, expect, vi } from "vitest";

const updateCarbIntakeFood = vi.hoisted(() => vi.fn().mockResolvedValue({}));
const deleteCarbIntakeFood = vi.hoisted(() => vi.fn().mockResolvedValue({}));
let breakdownImpl: () => Promise<unknown>;

vi.mock("#lib/api/generated/nutritions.generated.remote.js", () => ({
  getCarbIntakeFoods: () => createQueryResource(() => breakdownImpl()),
  addCarbIntakeFood: () => Promise.resolve({}),
  deleteCarbIntakeFood,
  updateCarbIntakeFood,
}));
vi.mock("#lib/api/generated/foods.generated.remote.js", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  getFoods: () => remoteQuery(() => []),
  getFavorites: () => remoteQuery(() => []),
  getRecentFoods: () => remoteQuery(() => []),
}));
vi.mock("svelte-sonner", () => ({ toast: { success: vi.fn(), error: vi.fn() } }));

import { CarbIntakeFoodInputMode } from "#lib/api/index.js";
import CarbIntakeSection from "./CarbIntakeSection.svelte";
import FoodBreakdown from "./FoodBreakdown.svelte";
import { overlayFocused } from "#lib/test-utils/overlay-focus.js";
import { createQueryResource, remoteQuery } from "#lib/test-stubs/remote-resource.js";

function rejection(status: number, message: string) {
  return Promise.reject({ status, body: { message } });
}

describe("FoodBreakdown", () => {
  it("shows the server's reason when the breakdown cannot load", async () => {
    breakdownImpl = () =>
      rejection(500, "The food database is being rebuilt. Try again in a minute.");

    await render(FoodBreakdown, {
      props: { carbIntakeId: "carb-1", totalCarbs: 40 },
    });

    await expect
      .element(page.getByText("The food database is being rebuilt. Try again in a minute."))
      .toBeVisible();
  });

  it("keeps its own sentence when the client wrote the reason", async () => {
    breakdownImpl = () => rejection(500, "An unexpected server error occurred.");

    await render(FoodBreakdown, {
      props: { carbIntakeId: "carb-1", totalCarbs: 40 },
    });

    await expect.element(page.getByText("Could not load food breakdown.")).toBeVisible();
  });

  it("says how much more the foods are than the entry", async () => {
    breakdownImpl = () =>
      Promise.resolve({
        foods: [{ id: "f1", note: "Pasta", carbs: 45 }],
        attributedCarbs: 45,
        unspecifiedCarbs: 0,
        excessCarbs: 15,
      });

    await render(FoodBreakdown, {
      props: { carbIntakeId: "carb-1", totalCarbs: 30 },
    });

    await expect.element(page.getByText("The foods are 15g more than the entry.")).toBeVisible();
    await expect.element(page.getByText(/Unspecified/)).not.toBeInTheDocument();
  });

  it("shows the carbs no food has when the foods are not more", async () => {
    breakdownImpl = () =>
      Promise.resolve({
        foods: [{ id: "f1", note: "Pasta", carbs: 20 }],
        attributedCarbs: 20,
        unspecifiedCarbs: 10,
        excessCarbs: 0,
      });

    await render(FoodBreakdown, {
      props: { carbIntakeId: "carb-1", totalCarbs: 30 },
    });

    await expect.element(page.getByText("Unspecified 10g")).toBeVisible();
    await expect.element(page.getByText(/more than the entry/)).not.toBeInTheDocument();
  });

  it("sends a cleared note as an empty text, which removes it", async () => {
    const entry = { id: "e1", carbs: 15, note: "With butter" };
    breakdownImpl = () =>
      Promise.resolve({ foods: [entry], attributedCarbs: 15, unspecifiedCarbs: 25 });
    await render(FoodBreakdown, {
      props: { carbIntakeId: "carb-1", totalCarbs: 40 },
    });

    await page.getByRole("button", { name: "Edit With butter" }).click();
    await page.getByLabelText("Note").fill(" ");
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
    expect(updateCarbIntakeFood.mock.calls[0][0].request.note).toBe("");
  });

  describe("of a stored 60 g entry with 20 g of toast and 12 g of milk", () => {
    beforeEach(() => {
      updateCarbIntakeFood.mockClear();
      const toast = { id: "e1", foodId: "f1", foodName: "Toast", portions: 2, carbsPerPortion: 10 };
      const milk = { id: "e2", foodId: "f2", foodName: "Milk", portions: 1, carbsPerPortion: 12 };
      breakdownImpl = async () => ({
        foods: [
          { ...toast, carbs: 20, timeOffsetMinutes: 30 },
          { ...milk, carbs: 12, timeOffsetMinutes: 0 },
        ],
        attributedCarbs: 32,
        unspecifiedCarbs: 28,
      });
    });
    const props = { carbIntakeId: "carb-1", totalCarbs: 60 };

    it("shows the total, each food as it was eaten, and what no food covers", async () => {
      await render(CarbIntakeSection, { carbIntakeId: "carb-1", carbIntake: { carbs: 60 } });

      await expect.element(page.getByText("60g", { exact: true })).toBeVisible();
      await expect.element(page.getByText("2 portions • 20g carbs • +30 min")).toBeVisible();
      await expect.element(page.getByText("Attributed 32g")).toBeVisible();
      await expect.element(page.getByText("Unspecified 28g")).toBeVisible();
    });

    it("deletes the food that its button names", async () => {
      await render(FoodBreakdown, props);

      await page.getByRole("button", { name: "Delete Milk" }).click();

      await vi.waitFor(() => expect(deleteCarbIntakeFood).toHaveBeenCalledOnce());
      expect(deleteCarbIntakeFood.mock.calls[0][0]).toMatchObject({ foodEntryId: "e2" });
    });

    it("offers a new food the carbs that no food covers", async () => {
      await render(FoodBreakdown, props);

      await page.getByRole("button", { name: "Add food" }).click();
      await overlayFocused();
      await page.getByPlaceholder("Search foods...").fill("Jam");
      await page.getByRole("option", { name: "Log without saving food" }).click();

      await expect
        .element(page.getByRole("button", { name: "Scale to fill remaining 28g" }))
        .toBeVisible();
    });

    it("lets an edited food take its own carbs and those no food covers, and keeps its offset", async () => {
      await render(FoodBreakdown, props);
      await page.getByRole("button", { name: "Edit Toast" }).click();
      await overlayFocused();
      const dialog = page.getByRole("dialog", { name: "Edit food entry" });
      const portions = dialog.getByLabelText("Portions");
      const carbs = dialog.getByLabelText("Carbs (g)");
      await expect.element(portions).toHaveValue(2);
      await expect.element(carbs).toHaveValue(20);
      await expect.element(dialog.getByText("Remaining to attribute")).toBeVisible();
      await expect.element(dialog.getByText("28g", { exact: true })).toBeVisible();

      await portions.fill("3");
      await expect.element(carbs).toHaveValue(30);
      await carbs.fill("25");
      await expect.element(portions).toHaveValue(2.5);
      await dialog.getByRole("button", { name: "Scale to fill remaining 48g" }).click();
      await expect.element(carbs).toHaveValue(48);
      await expect.element(portions).toHaveValue(4.8);
      await dialog.getByRole("button", { name: "Save" }).click();

      await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
      expect(updateCarbIntakeFood.mock.calls[0]).toEqual([
        {
          id: "carb-1",
          foodEntryId: "e1",
          request: {
            foodId: "f1",
            carbs: 48,
            timeOffsetMinutes: 30,
            note: "",
            inputMode: CarbIntakeFoodInputMode.Carbs,
          },
        },
      ]);
    });
  });
});
