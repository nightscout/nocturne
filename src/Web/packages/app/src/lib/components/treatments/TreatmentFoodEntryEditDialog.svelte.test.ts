import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { beforeEach, describe, expect, it, vi } from "vitest";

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

async function open() {
  await render(TreatmentFoodEntryEditDialog, {
    open: true,
    onOpenChange: vi.fn(),
    entry: toast,
    carbIntakeId: "carb-1",
    totalCarbs: 40,
    remainingCarbs: 40,
  });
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
    expect(sent()).toEqual({ timeOffsetMinutes: 0, note: "With butter" });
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
});
