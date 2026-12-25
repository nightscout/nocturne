import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import { emulateTouch, isBelow } from "#lib/test-stubs/touch-device.js";
import MealSuggestionRow from "./MealSuggestionRow.svelte";
import type { SuggestedMealMatch } from "#lib/api/index.js";

// The API serialises absent names and scores as null, which the generated type omits.
type SuggestionOverrides = {
  [K in keyof SuggestedMealMatch]?: SuggestedMealMatch[K] | null;
};

function make_suggestion(overrides: SuggestionOverrides = {}) {
  return {
    foodName: "Apple",
    mealName: null,
    carbs: 25,
    matchScore: 0.85,
    ...overrides,
  } as SuggestedMealMatch;
}

describe("MealSuggestionRow", () => {
  it("renders food name and carb info", async () => {
    await render(MealSuggestionRow, {
      suggestion: make_suggestion(),
      onAccept: () => {},
      onDismiss: () => {},
      onReview: () => {},
    });

    await expect.element(page.getByText("Apple")).toBeVisible();
    await expect.element(page.getByText(/25g carbs/)).toBeVisible();
    await expect.element(page.getByText(/85% match/)).toBeVisible();
  });

  it("falls back to mealName when foodName is null", async () => {
    await render(MealSuggestionRow, {
      suggestion: make_suggestion({ foodName: null, mealName: "Lunch" }),
      onAccept: () => {},
      onDismiss: () => {},
      onReview: () => {},
    });

    await expect.element(page.getByText("Lunch")).toBeVisible();
  });

  it("falls back to 'Food entry' when both names are null", async () => {
    await render(MealSuggestionRow, {
      suggestion: make_suggestion({ foodName: null, mealName: null }),
      onAccept: () => {},
      onDismiss: () => {},
      onReview: () => {},
    });

    await expect.element(page.getByText("Food entry")).toBeVisible();
  });

  it("renders Dismiss, Review, and Accept buttons", async () => {
    await render(MealSuggestionRow, {
      suggestion: make_suggestion(),
      onAccept: () => {},
      onDismiss: () => {},
      onReview: () => {},
    });

    await expect.element(page.getByRole("button", { name: "Dismiss" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Review" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Accept" })).toBeVisible();
  });

  it("calls onAccept when Accept is clicked", async () => {
    const on_accept = vi.fn();
    const suggestion = make_suggestion();

    await render(MealSuggestionRow, {
      suggestion,
      onAccept: on_accept,
      onDismiss: () => {},
      onReview: () => {},
    });

    await page.getByRole("button", { name: "Accept" }).click();
    expect(on_accept).toHaveBeenCalledWith(suggestion);
  });

  it("calls onDismiss when Dismiss is clicked", async () => {
    const on_dismiss = vi.fn();
    const suggestion = make_suggestion();

    await render(MealSuggestionRow, {
      suggestion,
      onAccept: () => {},
      onDismiss: on_dismiss,
      onReview: () => {},
    });

    await page.getByRole("button", { name: "Dismiss" }).click();
    expect(on_dismiss).toHaveBeenCalledWith(suggestion);
  });

  it("calls onReview when Review is clicked", async () => {
    const on_review = vi.fn();
    const suggestion = make_suggestion();

    await render(MealSuggestionRow, {
      suggestion,
      onAccept: () => {},
      onDismiss: () => {},
      onReview: on_review,
    });

    await page.getByRole("button", { name: "Review" }).click();
    expect(on_review).toHaveBeenCalledWith(suggestion);
  });

  it("rounds match score to nearest integer", async () => {
    await render(MealSuggestionRow, {
      suggestion: make_suggestion({ matchScore: 0.876 }),
      onAccept: () => {},
      onDismiss: () => {},
      onReview: () => {},
    });

    await expect.element(page.getByText(/88% match/)).toBeVisible();
  });

  it("handles zero match score", async () => {
    await render(MealSuggestionRow, {
      suggestion: make_suggestion({ matchScore: 0 }),
      onAccept: () => {},
      onDismiss: () => {},
      onReview: () => {},
    });

    await expect.element(page.getByText(/0% match/)).toBeVisible();
  });

  it("handles null match score", async () => {
    await render(MealSuggestionRow, {
      suggestion: make_suggestion({ matchScore: null }),
      onAccept: () => {},
      onDismiss: () => {},
      onReview: () => {},
    });

    await expect.element(page.getByText(/0% match/)).toBeVisible();
  });
});

describe("on a phone", () => {
  const original = [window.innerWidth, window.innerHeight] as const;

  beforeEach(async () => {
    await emulateTouch(true);
    await page.viewport(360, 800);
  });
  afterEach(async () => {
    await emulateTouch(false);
    await page.viewport(...original);
  });

  it("puts the answers below the name of the food", async () => {
    await render(MealSuggestionRow, {
      suggestion: make_suggestion(),
      onAccept: () => {},
      onDismiss: () => {},
      onReview: () => {},
    });

    const name = page.getByText(make_suggestion().foodName!, { exact: true }).element();
    for (const answer of ["Dismiss", "Review", "Accept"])
      expect(isBelow(page.getByRole("button", { name: answer }).element(), name)).toBe(true);
  });
});
