import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import type { Food } from "#lib/api/index.js";

const mocks = vi.hoisted(() => ({
  foods: Array.from({ length: 130 }, (_, i) => ({
    _id: `f${i}`,
    name: `Food ${String(i).padStart(3, "0")}`,
    category: "Fruit",
    carbs: i,
    portion: 100,
    unit: "g",
  })) as Food[],
  updateFood: vi.fn(),
  deleteFood: vi.fn(),
  addFavorite: vi.fn(),
  toastError: vi.fn(),
}));

vi.mock("svelte-sonner", () => ({
  toast: { error: mocks.toastError, success: vi.fn() },
}));
vi.mock("#lib/api/generated/foods.generated.remote.js", () => ({
  getFoods: vi.fn(() => remoteQuery(() => mocks.foods)),
  getFavorites: vi.fn(() => remoteQuery(() => [])),
  createFood: vi.fn(),
  updateFood: mocks.updateFood,
  addFavorite: mocks.addFavorite,
  removeFavorite: vi.fn(),
  getFoodAttributionCount: vi.fn(() => remoteQuery(() => ({ count: 0 }))),
}));
vi.mock("./data.remote", () => ({ deleteFood: mocks.deleteFood }));

import FoodPage from "./+page.svelte";

const submitEditor = () => {
  const form = page.getByRole("button", { name: "Save changes" }).element().closest("form");
  form?.requestSubmit();
};

async function openEditor() {
  await render(FoodPage);
  await expect.element(page.getByText("Food 000")).toBeInTheDocument();
  await page.getByText("Food 000").click();
  await expect.element(page.getByRole("button", { name: "Save changes" })).toBeVisible();
}

describe("the food list", () => {
  beforeEach(() => {
    mocks.updateFood.mockReset();
    mocks.deleteFood.mockReset();
    mocks.toastError.mockReset();
  });

  it("reaches every food without a search by showing more", async () => {
    await render(FoodPage);
    await expect.element(page.getByText("Food 059")).toBeInTheDocument();
    expect(page.getByText("Food 060").elements()).toHaveLength(0);
    await expect.element(page.getByText("Showing 60 of 130 foods.")).toBeVisible();

    await page.getByRole("button", { name: "Show 60 more" }).click();
    await expect.element(page.getByText("Food 060")).toBeInTheDocument();
    await expect.element(page.getByText("Showing 120 of 130 foods.")).toBeVisible();

    await page.getByRole("button", { name: "Show 10 more" }).click();
    await expect.element(page.getByText("Food 129")).toBeInTheDocument();
    expect(page.getByRole("button", { name: /^Show \d+ more$/ }).elements()).toHaveLength(0);
  });
});

describe("the inline food editor", () => {
  beforeEach(() => {
    mocks.updateFood.mockReset();
    mocks.deleteFood.mockReset();
    mocks.toastError.mockReset();
  });

  it("sends one update for a save made twice while the first is running, and disables Save", async () => {
    let finish: (food: Food) => void = () => {};
    mocks.updateFood.mockReturnValue(new Promise<Food>((resolve) => (finish = resolve)));
    await openEditor();

    submitEditor();
    submitEditor();

    await expect.element(page.getByRole("button", { name: "Save changes" })).toBeDisabled();
    expect(mocks.updateFood).toHaveBeenCalledTimes(1);

    finish({ ...mocks.foods[0] });
    await expect
      .element(page.getByRole("button", { name: "Save changes" }))
      .not.toBeInTheDocument();
    expect(mocks.updateFood).toHaveBeenCalledTimes(1);
  });

  it("says so once when the update fails, and enables Save again", async () => {
    mocks.updateFood.mockRejectedValue(new Error("down"));
    await openEditor();

    submitEditor();

    await vi.waitFor(() => expect(mocks.toastError).toHaveBeenCalledTimes(1));
    expect(mocks.toastError).toHaveBeenCalledWith("Failed to update food");
    await expect.element(page.getByRole("button", { name: "Save changes" })).toBeEnabled();
  });

  it("sends one delete for a confirm made twice, and disables the controls while it runs", async () => {
    let finish: () => void = () => {};
    mocks.deleteFood.mockReturnValue(new Promise<void>((resolve) => (finish = resolve)));
    await openEditor();

    await page.getByRole("button", { name: "Delete" }).click();
    const confirm = page.getByRole("button", { name: "Delete" }).first();
    const button = confirm.element();
    button.dispatchEvent(new MouseEvent("click", { bubbles: true }));
    button.dispatchEvent(new MouseEvent("click", { bubbles: true }));

    await expect.element(confirm).toBeDisabled();
    await expect.element(page.getByRole("button", { name: "Save changes" })).toBeDisabled();
    expect(mocks.deleteFood).toHaveBeenCalledTimes(1);

    finish();
    await expect
      .element(page.getByRole("button", { name: "Save changes" }))
      .not.toBeInTheDocument();
    expect(mocks.deleteFood).toHaveBeenCalledTimes(1);
  });
});

describe("the favourite star", () => {
  const star = () =>
    page
      .getByTestId("food-row")
      .first()
      .getByRole("button", { name: /to favorites$|from favorites$/ });

  beforeEach(() => {
    mocks.addFavorite.mockReset();
    mocks.toastError.mockReset();
  });

  it("sends one call for a double click, and disables the star while it runs", async () => {
    let finish: () => void = () => {};
    mocks.addFavorite.mockReturnValue(new Promise<void>((resolve) => (finish = resolve)));
    await render(FoodPage);
    await expect.element(star()).toBeVisible();

    const button = star().element();
    button.dispatchEvent(new MouseEvent("click", { bubbles: true }));
    button.dispatchEvent(new MouseEvent("click", { bubbles: true }));

    await expect.element(star()).toBeDisabled();
    expect(mocks.addFavorite).toHaveBeenCalledTimes(1);

    finish();
    await expect.element(star()).toBeEnabled();
    expect(mocks.addFavorite).toHaveBeenCalledTimes(1);
  });

  it("says so once when the call fails, and puts the star back", async () => {
    mocks.addFavorite.mockRejectedValue(new Error("down"));
    await render(FoodPage);
    await expect.element(star()).toBeVisible();

    await star().click();

    await vi.waitFor(() => expect(mocks.toastError).toHaveBeenCalledTimes(1));
    expect(mocks.toastError).toHaveBeenCalledWith("Failed to update favorite");
    await expect.element(star()).toBeEnabled();
    await expect.element(star()).toHaveAttribute("aria-pressed", "false");
  });

  for (const key of ["{Enter}", "{ }"]) {
    it(`toggles with ${key} on the star and leaves the row closed`, async () => {
      mocks.addFavorite.mockResolvedValue(undefined);
      await render(FoodPage);
      await expect.element(star()).toHaveAccessibleName("Add to favorites");

      star().element().focus();
      await userEvent.keyboard(key);

      await vi.waitFor(() => expect(mocks.addFavorite).toHaveBeenCalledTimes(1));
      expect(page.getByRole("button", { name: "Save changes" }).elements()).toHaveLength(0);
    });
  }
});
