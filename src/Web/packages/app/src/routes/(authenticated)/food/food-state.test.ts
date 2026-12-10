import { beforeEach, describe, expect, it, vi } from "vitest";
import type { Food } from "#lib/api/index.js";

const { createFood, addFavorite, removeFavorite, getFavorites, toastError } = vi.hoisted(() => ({
  createFood: vi.fn<(food: Food) => Promise<Food | undefined>>(),
  addFavorite: vi.fn<(id: string) => Promise<unknown>>(),
  removeFavorite: vi.fn<(id: string) => Promise<unknown>>(),
  getFavorites: vi.fn(),
  toastError: vi.fn(),
}));

vi.mock("svelte-sonner", () => ({ toast: { error: toastError, success: vi.fn() } }));
vi.mock("#lib/api/generated/foods.generated.remote.js", () => ({
  getFoods: vi.fn(),
  createFood,
  updateFood: vi.fn(),
  getFavorites,
  addFavorite,
  removeFavorite,
  getFoodAttributionCount: vi.fn(),
}));
vi.mock("./data.remote", () => ({ deleteFood: vi.fn() }));

import { FoodState } from "./food-state.svelte";

const draft = { name: "Greek yogurt", carbs: 6, portion: 100, unit: "g" } as Food;

describe("FoodState.addFood", () => {
  beforeEach(() => {
    createFood.mockReset();
    toastError.mockReset();
  });

  it("adds the created food and posts no toast of its own", async () => {
    createFood.mockResolvedValue({ ...draft, _id: "f1" });
    const state = new FoodState();

    await expect(state.addFood(draft)).resolves.toMatchObject({ _id: "f1" });
    expect(state.foods.map((f) => f._id)).toEqual(["f1"]);
    expect(toastError).not.toHaveBeenCalled();
  });

  it("rejects a create that comes back without an id, and toasts nothing itself", async () => {
    createFood.mockResolvedValue({ ...draft });
    const state = new FoodState();

    await expect(state.addFood(draft)).rejects.toThrow();
    expect(state.foods).toEqual([]);
    expect(toastError).not.toHaveBeenCalled();
  });

  it("rejects a failed create, and toasts nothing itself", async () => {
    createFood.mockRejectedValue(new Error("boom"));
    const state = new FoodState();

    await expect(state.addFood(draft)).rejects.toThrow("boom");
    expect(state.foods).toEqual([]);
    expect(toastError).not.toHaveBeenCalled();
  });
});

describe("FoodState.toggleFavorite", () => {
  const query = <T,>(value: T) => Object.assign(Promise.resolve(value), { refresh: async () => {} });

  beforeEach(() => {
    addFavorite.mockReset();
    removeFavorite.mockReset();
    getFavorites.mockReset();
    toastError.mockReset();
  });

  it("adds and removes a favourite", async () => {
    addFavorite.mockResolvedValue(undefined);
    removeFavorite.mockResolvedValue(undefined);
    const state = new FoodState();

    await state.toggleFavorite("f1");
    expect(state.isFavorite("f1")).toBe(true);
    expect(addFavorite).toHaveBeenCalledWith("f1");

    await state.toggleFavorite("f1");
    expect(state.isFavorite("f1")).toBe(false);
    expect(removeFavorite).toHaveBeenCalledWith("f1");
  });

  it("rejects a failed call with the favourites as the server holds them, and toasts nothing itself", async () => {
    addFavorite.mockRejectedValue(new Error("down"));
    getFavorites.mockReturnValue(query([{ _id: "f2" }]));
    const state = new FoodState();

    await expect(state.toggleFavorite("f1")).rejects.toThrow("down");
    expect([...state.favorites]).toEqual(["f2"]);
    expect(toastError).not.toHaveBeenCalled();
  });
});
