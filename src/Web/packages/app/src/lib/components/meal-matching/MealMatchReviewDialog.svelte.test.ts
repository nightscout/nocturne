import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import { page as pageState } from "$app/state";
import type { ConnectorFoodEntry, SuggestedMealMatch } from "#lib/api/index.js";
import { updatedBy } from "#lib/test-stubs/remote-resource.js";

const remote = vi.hoisted(() => ({
  foodEntry: undefined as ConnectorFoodEntry | undefined,
  getSuggestions: Symbol("getSuggestions"),
  getMeals: Symbol("getMeals"),
  getFoodsWithoutCarbs: Symbol("getFoodsWithoutCarbs"),
  accepted: [] as unknown[],
}));

vi.mock("#lib/api/generated/mealMatchings.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getFoodEntry: () => remoteQuery(() => remote.foodEntry),
    getSuggestions: remote.getSuggestions,
    getFoodsWithoutCarbs: remote.getFoodsWithoutCarbs,
    acceptMatch: remoteCommand((request) => void remote.accepted.push(request)),
    dismissMatch: remoteCommand(() => undefined),
  };
});

vi.mock("#lib/api/generated/nutritions.generated.remote.js", () => ({
  getMeals: remote.getMeals,
}));

vi.mock("svelte-sonner", () => ({ toast: { success: vi.fn(), error: vi.fn() } }));

vi.mock("$app/state", async (original) => {
  const { reactiveFields } = await import("#lib/test-stubs/reactive-fields.svelte.js");
  const stub = await original<typeof import("$app/state")>();
  return { ...stub, page: reactiveFields({ ...stub.page }) };
});

import { tick } from "svelte";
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

  describe("on the patient's clock", () => {
    beforeEach(() => {
      remote.accepted = [];
    });
    afterEach(() => {
      pageState.data = {};
    });

    const time = () => page.getByLabelText("When did you eat?");
    const date = () => document.querySelector<HTMLInputElement>("#eat-date")!;
    const accepted = async () => {
      await page.getByRole("button", { name: "Accept" }).click();
      await vi.waitFor(() => expect(remote.accepted).toHaveLength(1));
      return remote.accepted[0];
    };

    it("shows and reads the time in the patient's zone", async () => {
      // 22:13:20 UTC on the 14th.
      pageState.data = { reportTimeZone: "Asia/Tokyo" };
      await open();

      await expect.element(time()).toHaveValue("07:13");
      expect(date().value).toBe("2023-11-15");
      await expect
        .element(page.getByText("Dates and times are in the Asia/Tokyo time zone."))
        .toBeVisible();
      await time().fill("08:13");

      expect(await accepted()).toMatchObject({ timeOffsetMinutes: 60 });
    });

    it("keeps the edits when the page's data is read again", async () => {
      pageState.data = { reportTimeZone: "Asia/Tokyo" };
      await open();
      await page.getByLabelText("Carbs (g)").fill("25");
      await time().fill("08:13");

      pageState.data = { reportTimeZone: "Asia/Tokyo" };
      await tick();

      await expect.element(page.getByLabelText("Carbs (g)")).toHaveValue(25);
      expect(await accepted()).toMatchObject({ carbs: 25, timeOffsetMinutes: 60 });
    });

    it("offers a logged time that differs from the bolus time by its date only", async () => {
      pageState.data = { reportTimeZone: "UTC" };
      await open({
        ...match,
        carbIntakeMills: Date.parse("2026-03-15T08:00:00Z"),
        consumedAt: "2026-03-14T08:00:00Z",
      });

      await page.getByRole("button", { name: "Logged time" }).click();

      expect(await accepted()).toMatchObject({ timeOffsetMinutes: -1440 });
    });

    it("keeps an untouched time in the second of two hours a clock change repeats", async () => {
      // 02:30 for the second time that night in Berlin.
      pageState.data = { reportTimeZone: "Europe/Berlin" };
      await open({ ...match, carbIntakeMills: Date.parse("2026-10-25T01:30:50Z") });

      await expect.element(time()).toHaveValue("02:30");
      expect(await accepted()).toMatchObject({ timeOffsetMinutes: 0 });
    });

    it("reads a logged time in the second of two repeated hours as logged", async () => {
      pageState.data = { reportTimeZone: "Europe/Berlin" };
      await open({
        ...match,
        carbIntakeMills: Date.parse("2026-10-25T01:00:00Z"),
        consumedAt: "2026-10-25T01:30:00Z",
      });

      await page.getByRole("button", { name: "Logged time" }).click();

      expect(await accepted()).toMatchObject({ timeOffsetMinutes: 30 });
    });

    it("takes the date of the logged time with it", async () => {
      pageState.data = { reportTimeZone: "UTC" };
      await open({
        ...match,
        carbIntakeMills: Date.parse("2026-03-15T00:10:00Z"),
        consumedAt: "2026-03-14T23:50:00Z",
      });

      await page.getByRole("button", { name: "Logged time" }).click();

      expect(date().value).toBe("2026-03-14");
      expect(await accepted()).toMatchObject({ timeOffsetMinutes: -20 });
    });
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
        expect(remote.accepted.at(-1)).toMatchObject({ carbs: null });
      } finally {
        remote.foodEntry = undefined;
      }
    });

    it("sends the amount a person gives, also 0", async () => {
      const { onComplete } = await open({ carbs: null, carbIntakeCarbs: 48 });

      await carbs().fill("0");
      await page.getByRole("button", { name: "Accept" }).click();

      await vi.waitFor(() => expect(onComplete).toHaveBeenCalled());
      expect(remote.accepted.at(-1)).toMatchObject({ carbs: 0 });
    });
  });
});
