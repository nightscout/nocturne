import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";

const foodRead = vi.hoisted(() => ({ error: undefined as unknown }));

vi.mock("#lib/api/generated/foods.generated.remote.js", () => ({
  getFood: () => remoteQuery(() => undefined, { error: () => foodRead.error }),
  getFoods: () => remoteQuery(() => []),
}));

import FoodPicker from "./FoodPicker.svelte";

describe("FoodPicker", () => {
  beforeEach(() => {
    foodRead.error = undefined;
  });

  it("names a picked food that no longer exists when its read answers 404", async () => {
    foodRead.error = { status: 404, message: "Not found" };
    await render(FoodPicker, { id: "foods", value: ["food-1"], onchange: () => {} });

    await expect.element(page.getByText("A food that no longer exists")).toBeVisible();
  });

  it("names a picked food the viewer cannot read when its read answers 403", async () => {
    foodRead.error = { status: 403, message: "Forbidden" };
    await render(FoodPicker, { id: "foods", value: ["food-1"], onchange: () => {} });

    await expect.element(page.getByText("A food you cannot read")).toBeVisible();
  });

  it("says a picked food could not load for any other failure", async () => {
    foodRead.error = { status: 500, message: "Internal Error" };
    await render(FoodPicker, { id: "foods", value: ["food-1"], onchange: () => {} });

    await expect.element(page.getByText("A food that Nocturne could not load")).toBeVisible();
  });
});
