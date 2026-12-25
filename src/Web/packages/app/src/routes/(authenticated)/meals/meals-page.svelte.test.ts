import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, it, expect, beforeEach, vi } from "vitest";
import { page as pageState } from "$app/state";
import type { MealEvent, SuggestedMealMatch } from "#lib/api/index.js";
import { remoteCommand, remoteQuery, updatedBy } from "#lib/test-stubs/remote-resource.js";

const fixture = (): MealEvent[] => [
  {
    isAttributed: false,
    totalCarbs: 40,
    totalInsulin: 4,
    carbIntakes: [{ id: "carb-1", mills: 1_700_000_000_000, carbs: 40 }],
    boluses: [{ id: "bolus-1", mills: 1_700_000_000_000, insulin: 4 }],
    foods: [],
  } as MealEvent,
];

const suggestionsFixture = (): SuggestedMealMatch[] => [
  {
    foodEntryId: "food-1",
    foodName: "Porridge",
    carbs: 40,
    carbIntakeId: "carb-1",
    matchScore: 0.9,
  },
];

const server = {
  meals: fixture(),
  dismissAnswer: (): Promise<unknown> => Promise.resolve(),
};
const shown = $state({ meals: fixture(), suggestions: suggestionsFixture() });
const mealsResource = remoteQuery(() => shown.meals, {
  refresh: () => {
    shown.meals = server.meals;
  },
});
/** What the meals list holds once an accept has landed on the server. */
let mealsAfterAccept: MealEvent[];

type Range = { from?: string; to?: string };
const { toastSuccess, asked } = vi.hoisted(() => ({
  toastSuccess: vi.fn(),
  asked: { meals: [] as Range[], suggestions: [] as Range[] },
}));

vi.mock("#lib/api/generated/nutritions.generated.remote.js", () => ({
  getMeals: ({ from, to }: Range) => {
    asked.meals.push({ from, to });
    return mealsResource;
  },
  addCarbIntakeFood: remoteCommand(() => Promise.resolve()),
  deleteCarbIntakeFood: remoteCommand(() => Promise.resolve()),
  updateCarbIntakeFood: remoteCommand(() => Promise.resolve()),
}));

vi.mock("#lib/api/generated/bolus.generated.remote.js", async () => {
  const { remoteFormFields } = await import("#lib/test-stubs/remote-resource.js");
  const form = () => ({ result: undefined, enhance: () => ({}), fields: remoteFormFields() });
  return {
    create: form(),
    update: form(),
    remove: remoteCommand((id) => {
      server.meals = server.meals.map((meal) => ({
        ...meal,
        boluses: meal.boluses?.filter((bolus) => bolus.id !== id),
      })) as MealEvent[];
      return Promise.resolve();
    }),
  };
});

vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getInsulins: () => remoteQuery(() => []),
}));

// The stub's `updates()` refreshes nothing, so the accept lands the refreshed lists itself.
vi.mock("#lib/api/generated/mealMatchings.generated.remote.js", () => ({
  getSuggestions: ({ from, to }: Range) => {
    asked.suggestions.push({ from, to });
    return remoteQuery(() => shown.suggestions);
  },
  getFoodEntry: () => remoteQuery(() => undefined),
  acceptMatch: remoteCommand(() => {
    server.meals = mealsAfterAccept;
    shown.meals = server.meals;
    shown.suggestions = [];
    return Promise.resolve();
  }),
  dismissMatch: remoteCommand(() => server.dismissAnswer()),
}));

vi.mock("sveltekit-search-params", () => ({ queryParameters: () => ({}) }));

vi.mock("svelte-sonner", async (original) => ({
  ...(await original<typeof import("svelte-sonner")>()),
  toast: { success: toastSuccess, error: vi.fn() },
}));
vi.mock("@nocturne/coach", () => ({ coachmark: () => () => {} }));

import { getMeals } from "#lib/api/generated/nutritions.generated.remote.js";
import { getSuggestions, acceptMatch } from "#lib/api/generated/mealMatchings.generated.remote.js";
import MealsPage from "./+page.svelte";

beforeEach(() => {
  toastSuccess.mockReset();
  server.meals = fixture();
  shown.meals = server.meals;
  shown.suggestions = suggestionsFixture();
  mealsAfterAccept = fixture();
  updatedBy(acceptMatch).length = 0;
  server.dismissAnswer = () => Promise.resolve();
});

const accept = () => page.getByRole("button", { name: "Accept" }).click();

describe("meals page", () => {
  it("refreshes the suggestions and the meals the page reads when a match is accepted", async () => {
    await render(MealsPage, {});

    await accept();

    await vi.waitFor(() => expect(updatedBy(acceptMatch)).toEqual([[getSuggestions, getMeals]]));
  });

  it("takes a dismissed suggestion off the page before the server answers", async () => {
    server.dismissAnswer = () => new Promise(() => {});
    await render(MealsPage, {});

    const dismiss = page.getByRole("button", { name: "Dismiss" });
    await expect.element(dismiss).toBeVisible();
    await dismiss.click();

    await vi.waitFor(() => expect(dismiss.elements()).toHaveLength(0));
  });

  it("puts a dismissed suggestion back when the server refuses", async () => {
    let refuse!: (err: unknown) => void;
    server.dismissAnswer = () => new Promise((_, reject) => (refuse = reject));
    await render(MealsPage, {});

    const dismiss = page.getByRole("button", { name: "Dismiss" });
    await dismiss.click();
    await vi.waitFor(() => expect(dismiss.elements()).toHaveLength(0));

    refuse(new Error("offline"));

    await expect.element(dismiss).toBeVisible();
  });

  it("drops a deleted bolus from the open insulin dialog", async () => {
    await render(MealsPage, {});

    await page.getByRole("button", { name: "4.0U" }).click();
    await page.getByRole("button", { name: "Delete bolus" }).click();
    await page.getByRole("button", { name: "Delete", exact: true }).click();

    await vi.waitFor(() =>
      expect(page.getByRole("button", { name: "Delete bolus" }).query()).toBeNull()
    );
    await expect.element(page.getByText("No insulin records for this meal")).toBeVisible();
  });
});

describe("meals page, accepting a match", () => {
  it("marks the matched meal's row and announces the accept", async () => {
    mealsAfterAccept = fixture().map((meal) => ({ ...meal, isAttributed: true }));
    await render(MealsPage, {});

    await accept();

    await expect.element(page.getByRole("status")).toMatchTextContent("Meal match accepted");
    await expect.element(page.getByText("Attributed", { exact: true })).toBeVisible();
    expect(toastSuccess).not.toHaveBeenCalled();
  });

  it("confirms with a toast under the unattributed filter, where the row leaves the list", async () => {
    mealsAfterAccept = [];
    await render(MealsPage, {});
    await page.getByRole("button", { name: "Unattributed only" }).click();

    await accept();

    await expect.poll(() => toastSuccess.mock.calls.length).toBe(1);
    expect(toastSuccess).toHaveBeenCalledWith("Meal match accepted");
    await expect.element(page.getByText("No meals found in this range.")).toBeVisible();
  });
});

describe("meals page, for a viewer in another time zone", () => {
  afterEach(() => {
    vi.useRealTimers();
    pageState.data = {};
  });

  it("asks for the patient's day, and groups, times and names the meals on the patient's clock", async () => {
    // 22:13 UTC on the 14th, where Tokyo is at 07:13 on the 15th.
    vi.useFakeTimers({ toFake: ["Date"], now: 1_700_000_000_000 });
    pageState.data = { reportTimeZone: "Asia/Tokyo" };
    shown.meals = fixture().map((meal) => ({
      ...meal,
      foods: [
        { id: "a", foodName: "Toast" },
        { id: "b", foodName: "Jam" },
      ],
    }));
    await render(MealsPage, {});

    await expect.element(page.getByText("Wednesday, November 15, 2023")).toBeVisible();
    await expect.element(page.getByText(/^7:13\sAM$/)).toBeVisible();
    await expect.element(page.getByText("Breakfast", { exact: true })).toBeVisible();
    await expect
      .element(page.getByText("Dates and times are in the Asia/Tokyo time zone."))
      .toBeVisible();
    const day = { from: "2023-11-14T15:00:00.000Z", to: "2023-11-15T14:59:59.999Z" };
    expect(asked.meals.at(-1)).toEqual(day);
    expect(asked.suggestions.at(-1)).toEqual(day);

    await page.getByRole("button", { name: "4.0U" }).click();
    await expect.element(page.getByText(/^7:13\sAM$/).nth(1)).toBeVisible();
  });
});
