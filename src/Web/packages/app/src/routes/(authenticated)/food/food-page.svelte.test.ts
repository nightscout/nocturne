import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import type { Food } from "#lib/api/index.js";

const mocks = vi.hoisted(() => ({
  query: <T>(value: T) => Object.assign(Promise.resolve(value), { refresh: async () => {} }),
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
  toastError: vi.fn(),
}));

vi.mock("svelte-sonner", () => ({
  toast: { error: mocks.toastError, success: vi.fn() },
}));
vi.mock("#lib/api/generated/foods.generated.remote.js", () => ({
  getFoods: vi.fn(() => mocks.query(mocks.foods)),
  getFavorites: vi.fn(() => mocks.query([])),
  createFood: vi.fn(),
  updateFood: mocks.updateFood,
  addFavorite: vi.fn(),
  removeFavorite: vi.fn(),
  getFoodAttributionCount: vi.fn(async () => ({ count: 0 })),
}));
vi.mock("./data.remote", () => ({ deleteFood: mocks.deleteFood }));

import FoodPage from "./+page.svelte";

const submitEditor = () => {
  const form = page.getByRole("button", { name: "Save changes" }).element().closest("form");
  form?.requestSubmit();
};

async function openEditor() {
  render(FoodPage);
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
    render(FoodPage);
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
    await expect.element(page.getByRole("button", { name: "Save changes" })).not.toBeInTheDocument();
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
    await expect.element(page.getByRole("button", { name: "Save changes" })).not.toBeInTheDocument();
    expect(mocks.deleteFood).toHaveBeenCalledTimes(1);
  });
});
