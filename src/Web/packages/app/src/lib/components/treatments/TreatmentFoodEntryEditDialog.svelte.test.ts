import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { CarbIntakeFoodInputMode, type TreatmentFood } from "#lib/api/index.js";

const remote = vi.hoisted(() => ({ sent: undefined as unknown }));

vi.mock("#lib/api/generated/nutritions.generated.remote.js", async () => {
  const { remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  return {
    updateCarbIntakeFood: remoteCommand((update) => {
      remote.sent = update;
    }),
  };
});

import TreatmentFoodEntryEditDialog from "./TreatmentFoodEntryEditDialog.svelte";

const soup: TreatmentFood = { id: "line-1", note: "Soup", carbs: 0, carbsUnknown: true };

async function open(entry: TreatmentFood) {
  await render(TreatmentFoodEntryEditDialog, {
    open: true,
    onOpenChange: vi.fn(),
    entry,
    carbIntakeId: "carb-1",
    totalCarbs: 48,
    remainingCarbs: 48,
  });
  // The dialog moves the focus into itself once it is open, which would take the keys of an earlier fill.
  await expect
    .poll(() => page.getByRole("dialog").element().contains(document.activeElement))
    .toBe(true);
}

const save = () => page.getByRole("button", { name: "Save" }).click();

beforeEach(() => {
  remote.sent = undefined;
});

describe("TreatmentFoodEntryEditDialog", () => {
  it.each([
    ["that the food list does not hold", soup],
    ["that the food list holds", { ...soup, foodId: "food-1", portions: 1, carbsPerPortion: 20 }],
  ])("keeps the carbs unknown when they are left empty, for a food %s", async (_, entry) => {
    await open(entry);
    await expect.element(page.getByLabelText("Carbs (g)")).toHaveValue(null);

    await page.getByLabelText("Carbs (g)").fill("12");
    await page.getByLabelText("Carbs (g)").fill("");
    await page.getByLabelText("Time offset (min)").fill("5");
    await save();

    await vi.waitFor(() => expect(remote.sent).toBeDefined());
    expect((remote.sent as { request: object }).request).toEqual({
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
    await save();

    await vi.waitFor(() =>
      expect(remote.sent).toMatchObject({
        request: { carbs: 12, inputMode: CarbIntakeFoodInputMode.Carbs },
      })
    );
  });

  it.each([
    ["that the food list does not hold", {}],
    ["that the food list holds", { foodId: "food-1", portions: 1, carbsPerPortion: 20 }],
  ])("keeps a real 0 g when only the time changes, for a food %s", async (_, listed) => {
    await open({ ...soup, ...listed, carbsUnknown: false });
    await expect.element(page.getByLabelText("Carbs (g)")).toHaveValue(0);

    await page.getByLabelText("Time offset (min)").fill("5");
    await save();

    await vi.waitFor(() => expect(remote.sent).toBeDefined());
    expect((remote.sent as { request: object }).request).toMatchObject({
      foodId: null,
      portions: undefined,
      carbs: undefined,
      inputMode: undefined,
    });
  });

  it("sends the portions a person changes", async () => {
    await open({ id: "line-1", foodId: "food-1", portions: 1, carbs: 20, carbsPerPortion: 20 });

    await page.getByLabelText("Portions").fill("2");
    await save();

    await vi.waitFor(() =>
      expect(remote.sent).toMatchObject({
        request: {
          foodId: "food-1",
          portions: 2,
          carbs: undefined,
          inputMode: CarbIntakeFoodInputMode.Portions,
        },
      })
    );
  });
});
