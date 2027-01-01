import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, it, expect, beforeEach, vi } from "vitest";
import { page as pageState } from "$app/state";
import type { ConnectorFoodEntry, MealEvent, SuggestedMealMatch } from "#lib/api/index.js";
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
  accepted: undefined as unknown,
};
const shown = $state({
  meals: fixture(),
  suggestions: suggestionsFixture(),
  foods: [] as ConnectorFoodEntry[],
  foodsFailed: false,
});
const mealsResource = remoteQuery(() => shown.meals, {
  refresh: () => {
    shown.meals = server.meals;
  },
});
/** What the meals list holds once an accept has landed on the server. */
let mealsAfterAccept: MealEvent[];

type Range = { from?: string; to?: string };
const { toastSaid, toastSuccess, asked } = vi.hoisted(() => ({
  toastSaid: vi.fn(),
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
  getFoodsWithoutCarbs: () =>
    Object.defineProperty(
      remoteQuery(() => shown.foods),
      "error",
      { get: () => (shown.foodsFailed ? new Error("offline") : undefined) }
    ),
  acceptMatch: remoteCommand((request) => {
    server.accepted = request;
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
  toast: Object.assign(toastSaid, { success: toastSuccess, error: vi.fn() }),
}));
vi.mock("@nocturne/coach", () => ({ coachmark: () => () => {} }));

import { getMeals } from "#lib/api/generated/nutritions.generated.remote.js";
import {
  getSuggestions,
  getFoodsWithoutCarbs,
  acceptMatch,
} from "#lib/api/generated/mealMatchings.generated.remote.js";
import MealsPage from "./+page.svelte";

beforeEach(() => {
  toastSaid.mockReset();
  toastSuccess.mockReset();
  server.meals = fixture();
  shown.meals = server.meals;
  shown.suggestions = suggestionsFixture();
  shown.foods = [];
  shown.foodsFailed = false;
  mealsAfterAccept = fixture();
  updatedBy(acceptMatch).length = 0;
  server.dismissAnswer = () => Promise.resolve();
});

const accept = () => page.getByRole("button", { name: "Accept" }).click();

describe("meals page", () => {
  it("refreshes the suggestions and the meals the page reads when a match is accepted", async () => {
    await render(MealsPage, {});

    await accept();

    await vi.waitFor(() =>
      expect(updatedBy(acceptMatch)).toEqual([[getSuggestions, getFoodsWithoutCarbs, getMeals]])
    );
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

    await page.getByRole("button", { name: "Close" }).click();
    await expect.poll(() => toastSaid.mock.calls[0]?.[0]).toBe("Deleted 4 U");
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
    shown.foods = [
      { id: "soup", foodName: "Soup", carbs: null, consumedAt: "2023-11-14T22:43:20Z" },
    ] as unknown as ConnectorFoodEntry[];
    await render(MealsPage, {});

    await expect.element(page.getByText("Wednesday, November 15, 2023")).toBeVisible();
    await expect.element(page.getByText(/^7:43\sAM$/)).toBeVisible();
    await expect.element(page.getByText(/^7:13\sAM$/)).toBeVisible();
    await expect.element(page.getByText("Breakfast", { exact: true })).toBeVisible();
    await expect
      .element(page.getByText("Dates and times are in the Asia/Tokyo time zone."))
      .toBeVisible();
    const day = { from: "2023-11-14T15:00:00.000Z", to: "2023-11-15T14:59:59.999Z" };
    expect(asked.meals.at(-1)).toEqual(day);
    expect(asked.suggestions.at(-1)).toEqual(day);

    const foods = page.getByRole("button", { name: /^Show the foods of the meal at 7:13\sAM$/ });
    await expect.element(foods).toHaveAttribute("aria-expanded", "false");
    await foods.click();
    await expect.element(foods).toHaveAttribute("aria-expanded", "true");

    await page.getByRole("button", { name: "4.0U" }).click();
    await expect.element(page.getByText(/^7:13\sAM$/).nth(1)).toBeVisible();
  });
});

describe("meals page, foods with no carbs of their own", () => {
  const at = 1_700_000_000_000;
  const food = (foodName: string, carbs: number | null, minutes = 30) =>
    ({
      id: foodName,
      foodName,
      mealName: "Lunch",
      carbs,
      protein: null,
      fat: 0,
      energy: 420,
      consumedAt: new Date(at + minutes * 60_000).toISOString(),
    }) as unknown as ConnectorFoodEntry;
  const row = (name: string) => page.getByRole("row").filter({ hasText: name });
  const collapse = () => page.getByText("1 meal").click();

  it("lists a food with unknown carbs apart from one with 0 g, in the order eaten", async () => {
    shown.foods = [food("Soup", null), food("Water", 0, -30)];
    await render(MealsPage, {});

    await expect.element(row("Soup")).toMatchTextContent("Carbs unknown");
    await expect.element(row("Soup")).not.toMatchTextContent(/\dg/);
    await expect.element(row("Water")).toMatchTextContent("0g");
    await expect.element(row("Water")).not.toMatchTextContent("unknown");
    const order = page
      .getByRole("row")
      .elements()
      .map((r) => ["Soup", "4.0U", "Water"].find((name) => r.textContent?.includes(name)))
      .filter(Boolean);
    expect(order).toEqual(["Soup", "4.0U", "Water"]);
    await expect.element(page.getByText("2 foods without a meal")).toBeVisible();
  });

  it("shows which nutrients of such a food are unknown", async () => {
    shown.foods = [food("Soup", null)];
    await render(MealsPage, {});

    await page.getByRole("button", { name: "Show the nutrients of Soup" }).click();

    const entry = page.getByTestId("meal-connector-entries");
    await expect.element(entry).toMatchTextContent(/Carbs\s*Unknown/);
    await expect.element(entry).toMatchTextContent(/Protein\s*Unknown/);
    await expect.element(entry).toMatchTextContent(/Fat\s*0 g/);
    await expect.element(entry).toMatchTextContent(/Energy\s*420 kJ/);
  });

  it("calls the total of the day a minimum when a food has unknown carbs", async () => {
    shown.foods = [food("Soup", null)];
    await render(MealsPage, {});
    await collapse();

    await expect.element(page.getByText("at least 40g")).toBeVisible();
  });

  it("does not call the total of the day a minimum for a food of 0 g", async () => {
    shown.foods = [food("Water", 0)];
    await render(MealsPage, {});
    await collapse();

    await expect.element(page.getByText("40g", { exact: true })).toBeVisible();
    expect(page.getByText(/at least/).query()).toBeNull();
  });

  it("calls the totals of a meal and its day a minimum when the server says so", async () => {
    server.meals = fixture().map((meal) => ({ ...meal, totalCarbsIsMinimum: true }));
    shown.meals = server.meals;
    await render(MealsPage, {});

    await expect.element(page.getByText("at least 40g")).toBeVisible();
    await collapse();
    await expect.element(page.getByText("at least 40g")).toBeVisible();
  });

  it("leaves such a food out under the unattributed filter and finds it by name", async () => {
    shown.foods = [food("Soup", null), food("Water", 0)];
    await render(MealsPage, {});

    await page.getByPlaceholder("Search meals...").fill("soup");
    await expect.element(row("Soup")).toBeVisible();
    await vi.waitFor(() => expect(row("Water").elements()).toHaveLength(0));

    await page.getByPlaceholder("Search meals...").fill("");
    await page.getByRole("button", { name: "Unattributed only" }).click();
    await vi.waitFor(() => expect(row("Soup").elements()).toHaveLength(0));
  });

  it("says that a total can be too low when the foods cannot be read", async () => {
    shown.foodsFailed = true;
    await render(MealsPage, {});

    await expect.element(page.getByText(/A carb total can be too low/)).toBeVisible();
  });

  it("offers only the foods with unknown carbs to a meal that already has a food", async () => {
    server.meals = fixture().map((meal) => ({ ...meal, isAttributed: true }));
    shown.meals = server.meals;
    shown.suggestions = [
      ...suggestionsFixture(),
      {
        ...suggestionsFixture()[0],
        foodName: "Soup",
        carbs: null,
      } as unknown as SuggestedMealMatch,
    ];
    await render(MealsPage, {});

    await expect.element(page.getByText("Soup")).toBeVisible();
    expect(page.getByText("Porridge").query()).toBeNull();
  });

  it("accepts a match of unknown carbs without an amount", async () => {
    shown.suggestions = [
      { ...suggestionsFixture()[0], carbs: null } as unknown as SuggestedMealMatch,
    ];
    await render(MealsPage, {});

    await expect.element(page.getByText("Carbs unknown · matched by time only")).toBeVisible();
    await accept();

    await vi.waitFor(() => expect(server.accepted).toMatchObject({ carbs: null }));
  });
});
