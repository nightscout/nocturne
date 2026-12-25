import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";

const updateCarbIntakeFood = vi.hoisted(() => vi.fn().mockResolvedValue({}));
let breakdownImpl: () => Promise<unknown>;

vi.mock("#lib/api/generated/nutritions.generated.remote.js", () => ({
  getCarbIntakeFoods: () => createQueryResource(() => breakdownImpl()),
  addCarbIntakeFood: () => Promise.resolve({}),
  deleteCarbIntakeFood: () => Promise.resolve({}),
  updateCarbIntakeFood,
}));

import FoodBreakdown from "./FoodBreakdown.svelte";
import { createQueryResource } from "#lib/test-stubs/remote-resource.js";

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

  it("sends a cleared note as an empty text, which removes it", async () => {
    const entry = { id: "e1", carbs: 15, note: "With butter" };
    breakdownImpl = () =>
      Promise.resolve({ foods: [entry], attributedCarbs: 15, unspecifiedCarbs: 25 });
    const { container } = await render(FoodBreakdown, {
      props: { carbIntakeId: "carb-1", totalCarbs: 40 },
    });

    await expect.element(page.getByText("With butter")).toBeVisible();
    container.querySelector(".lucide-pencil")!.closest("button")!.click();
    await page.getByLabelText("Note").fill(" ");
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(updateCarbIntakeFood).toHaveBeenCalledOnce());
    expect(updateCarbIntakeFood.mock.calls[0][0].request.note).toBe("");
  });
});
