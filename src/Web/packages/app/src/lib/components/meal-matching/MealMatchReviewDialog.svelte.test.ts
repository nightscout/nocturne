import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import type { ConnectorFoodEntry, SuggestedMealMatch } from "#lib/api/index.js";
import { updatedBy } from "#lib/test-stubs/remote-resource.js";

const remote = vi.hoisted(() => ({
  foodEntry: undefined as ConnectorFoodEntry | undefined,
  getSuggestions: Symbol("getSuggestions"),
  getMeals: Symbol("getMeals"),
  getFoodsWithoutCarbs: Symbol("getFoodsWithoutCarbs"),
  accepted: undefined as unknown,
}));

vi.mock("#lib/api/generated/mealMatchings.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getFoodEntry: () => remoteQuery(() => remote.foodEntry),
    getSuggestions: remote.getSuggestions,
    getFoodsWithoutCarbs: remote.getFoodsWithoutCarbs,
    acceptMatch: remoteCommand((request) => {
      remote.accepted = request;
    }),
    dismissMatch: remoteCommand(() => undefined),
  };
});

vi.mock("#lib/api/generated/nutritions.generated.remote.js", () => ({
  getMeals: remote.getMeals,
}));

vi.mock("svelte-sonner", () => ({ toast: { success: vi.fn(), error: vi.fn() } }));

import { acceptMatch, dismissMatch } from "#lib/api/generated/mealMatchings.generated.remote.js";
import MealMatchReviewDialog from "./MealMatchReviewDialog.svelte";

const match: SuggestedMealMatch = {
  foodEntryId: "food-1",
  foodName: "Porridge",
  carbs: 40,
  carbIntakeId: "carb-1",
  carbIntakeCarbs: 40,
  carbIntakeMills: 1_700_000_000_000,
  consumedAt: new Date(1_700_000_000_000).toISOString(),
};

async function open(overrides: Partial<Record<keyof SuggestedMealMatch, unknown>> = {}) {
  const onComplete = vi.fn();
  await render(MealMatchReviewDialog, {
    open: true,
    onOpenChange: vi.fn(),
    match: { ...match, ...overrides } as SuggestedMealMatch,
    onComplete,
  });
  return { onComplete };
}

describe("MealMatchReviewDialog", () => {
  it("shows the logged amount once, beside the portions of the food it holds", async () => {
    remote.foodEntry = { carbs: 40, servings: 20, servingDescription: "1 loaf" };
    try {
      await open();

      await expect.element(page.getByText("1 loaf · 20 portions")).toBeVisible();
    } finally {
      remote.foodEntry = undefined;
    }
  });

  it("has the server refresh the suggestions and the meals when a match is accepted", async () => {
    const { onComplete } = await open();

    await page.getByRole("button", { name: "Accept" }).click();

    await vi.waitFor(() => expect(onComplete).toHaveBeenCalled());
    expect(updatedBy(acceptMatch)).toEqual([
      [remote.getSuggestions, remote.getFoodsWithoutCarbs, remote.getMeals],
    ]);
  });

  it("accepts no match while its carbs are empty", async () => {
    await open();
    const accept = page.getByRole("button", { name: "Accept" });

    await page.getByLabelText("Carbs (g)").fill("");
    await expect.element(accept).toBeDisabled();
    await page.getByLabelText("Carbs (g)").fill("12.5");
    await expect.element(accept).toBeEnabled();
  });

  it("has the server refresh the suggestions when a match is dismissed", async () => {
    const { onComplete } = await open();

    await page.getByRole("button", { name: "Dismiss" }).click();

    await vi.waitFor(() => expect(onComplete).toHaveBeenCalled());
    expect(updatedBy(dismissMatch)).toEqual([[remote.getSuggestions]]);
  });

  describe("with carbs the source did not send", () => {
    const carbs = () => page.getByLabelText("Carbs (g)");

    it("starts empty and accepts no amount", async () => {
      remote.foodEntry = { foodName: "Soup", carbs: null } as unknown as ConnectorFoodEntry;
      try {
        const { onComplete } = await open({ carbs: null, carbIntakeCarbs: 48 });

        await expect.element(carbs()).toHaveValue(null);
        await expect.element(page.getByText("Carbs unknown")).toBeVisible();
        await expect.element(page.getByText(/keep them unknown/)).toBeVisible();
        await page.getByRole("button", { name: "Accept" }).click();

        await vi.waitFor(() => expect(onComplete).toHaveBeenCalled());
        expect(remote.accepted).toMatchObject({ carbs: null });
      } finally {
        remote.foodEntry = undefined;
      }
    });

    it("sends the amount a person gives, also 0", async () => {
      const { onComplete } = await open({ carbs: null, carbIntakeCarbs: 48 });

      await carbs().fill("0");
      await page.getByRole("button", { name: "Accept" }).click();

      await vi.waitFor(() => expect(onComplete).toHaveBeenCalled());
      expect(remote.accepted).toMatchObject({ carbs: 0 });
    });
  });
});
