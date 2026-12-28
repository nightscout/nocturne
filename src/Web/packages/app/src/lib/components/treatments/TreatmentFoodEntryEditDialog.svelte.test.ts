import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { CarbIntakeFoodInputMode, type TreatmentFood } from "#lib/api/index.js";

const updateCarbIntakeFood = vi.hoisted(() => vi.fn());
vi.mock("svelte-sonner", () => ({ toast: { error: vi.fn(), success: vi.fn() } }));
vi.mock("#lib/api/generated/nutritions.generated.remote.js", () => ({ updateCarbIntakeFood }));
const food = { _id: "f1", type: "food", name: "Toast", carbs: 15, portion: 1, unit: "slice" };
vi.mock("#lib/api/generated/foods.generated.remote.js", () => ({
  getFood: () => remoteQuery(() => food),
  getFoods: () => remoteQuery(() => [food]),
  createFood: vi.fn(),
  updateFood: async ({ request }: { request: object }) => ({ ...food, ...request }),
}));

import TreatmentFoodEntryEditDialog from "./TreatmentFoodEntryEditDialog.svelte";

const toast = {
  id: "e1",
  foodId: "f1",
  foodName: "Toast",
  portions: 1,
  carbsPerPortion: 15,
  carbs: 15,
};

const soup: TreatmentFood = { id: "line-1", note: "Soup", carbs: 0, carbsUnknown: true };

async function open(entry: TreatmentFood = toast) {
  await render(TreatmentFoodEntryEditDialog, {
    open: true,
    onOpenChange: vi.fn(),
    entry,
    carbIntakeId: "carb-1",
    totalCarbs: 40,
    remainingCarbs: 40,
  });
  // The dialog moves the focus into itself once it is open, which would take the keys of an earlier fill.
  await expect
    .poll(() => page.getByRole("dialog").element().contains(document.activeElement))
    .toBe(true);
}
const save = page.getByRole("button", { name: "Save" });
const portions = page.getByLabelText("Portions");
const carbs = page.getByLabelText("Carbs (g)");
const sent = () => updateCarbIntakeFood.mock.calls[0][0].request;

describe("TreatmentFoodEntryEditDialog", () => {
  beforeEach(() => {
    updateCarbIntakeFood.mockReset();
  });

  it("holds the save while the amount is empty, and does not take it for 0", async () => {
    await open();

    for (const field of [portions, carbs]) {
      await field.fill("");
      await expect.element(save).toBeDisabled();
      await userEvent.tab();
      await expect.element(page.getByText("Enter how much you ate.")).toBeVisible();
    }
    await portions.fill("2");
    await save.click();
    await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
    expect(sent()).toMatchObject({ portions: 2 });
  });

  it("saves carbs that make a portion between two steps of its field", async () => {
    await open();

    await carbs.fill("5");
    await expect.element(portions).toHaveValue(0.33);
    await save.click();
    await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
    expect(sent()).toMatchObject({ carbs: 5 });
  });

  it("sends no amount when only the note was changed, so that the stored one stays", async () => {
    await open();

    await page.getByLabelText("Note").fill("With butter");
    await save.click();
    await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
    expect(sent()).toEqual({ foodId: null, timeOffsetMinutes: 0, note: "With butter" });
  });

  it.each([
    ["renamed", /^Name/, "Rye toast", undefined],
    ["given other carbs", /^Carbs(?! \(g\))/, "20", 1],
  ])(
    "sends the amount after the food was %s only when that changes it",
    async (_, label, text, portion) => {
      await open();
      await page.getByRole("button", { name: "Edit food" }).click();
      const foodDialog = page.getByRole("dialog").last();
      await foodDialog.getByLabelText(label).fill(text);
      await foodDialog.getByRole("button", { name: /^(Update|Save)/ }).click();
      await expect.element(page.getByText("Edit food entry")).toBeVisible();
      await save.click();

      await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
      expect(sent().portions).toBe(portion);
    }
  );

  it("takes only whole minutes", async () => {
    await open();

    await page.getByLabelText("Time offset (min)").fill("-7.5");
    await userEvent.tab();
    await expect
      .element(page.getByText("Enter a whole number in Time offset (min)."))
      .toBeVisible();
    await expect.element(save).toBeDisabled();
    await page.getByLabelText("Time offset (min)").fill("-7");
    await save.click();
    await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
    expect(sent()).toMatchObject({ timeOffsetMinutes: -7 });
  });

  it.each([
    ["that the food list does not hold", soup],
    ["that the food list holds", { ...soup, foodId: "food-1", portions: 1, carbsPerPortion: 20 }],
  ])("keeps the carbs unknown when they are left empty, for a food %s", async (_, entry) => {
    await open(entry);
    await expect.element(page.getByLabelText("Carbs (g)")).toHaveValue(null);

    await page.getByLabelText("Carbs (g)").fill("12");
    await page.getByLabelText("Carbs (g)").fill("");
    await page.getByLabelText("Time offset (min)").fill("5");
    await save.click();

    await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
    expect(sent()).toEqual({
      foodId: null,
      portions: undefined,
      carbs: undefined,
      timeOffsetMinutes: 5,
      note: "Soup",
      inputMode: undefined,
    });
  });

  it("sends the carbs a person gives a food with unknown carbs", async () => {
    await open(soup);

    await page.getByLabelText("Carbs (g)").fill("12");
    await save.click();

    await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
    expect(sent()).toMatchObject({ carbs: 12, inputMode: CarbIntakeFoodInputMode.Carbs });
  });

  it.each([
    ["that the food list does not hold", {}],
    ["that the food list holds", { foodId: "food-1", portions: 1, carbsPerPortion: 20 }],
  ])("keeps a real 0 g when only the time changes, for a food %s", async (_, listed) => {
    await open({ ...soup, ...listed, carbsUnknown: false });
    await expect.element(page.getByLabelText("Carbs (g)")).toHaveValue(0);

    await page.getByLabelText("Time offset (min)").fill("5");
    await save.click();

    await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
    expect(sent()).toMatchObject({
      foodId: null,
      portions: undefined,
      carbs: undefined,
      inputMode: undefined,
    });
  });

  it("sends the portions a person changes", async () => {
    await open({ id: "line-1", foodId: "food-1", portions: 1, carbs: 20, carbsPerPortion: 20 });

    await page.getByLabelText("Portions").fill("2");
    await save.click();

    await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
    expect(sent()).toMatchObject({
      foodId: "food-1",
      portions: 2,
      carbs: undefined,
      inputMode: CarbIntakeFoodInputMode.Portions,
    });
  });
});
