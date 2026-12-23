import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";

const catalogue = vi.hoisted(() => ({ error: undefined as unknown }));

vi.mock("#lib/api/generated/foods.generated.remote.js", () => ({
  getFoods: () => remoteQuery(() => undefined, { error: () => catalogue.error }),
}));

import FoodCategoryInput from "./FoodCategoryInput.svelte";

describe("FoodCategoryInput", () => {
  beforeEach(() => {
    catalogue.error = undefined;
  });

  it("says the access has no food data when the catalogue read answers 403", async () => {
    catalogue.error = { status: 403, message: "Forbidden" };
    await render(FoodCategoryInput, { id: "category", value: undefined, onchange: () => {} });

    await expect
      .element(
        page.getByText("Your access does not include food data, so no categories are offered.")
      )
      .toBeVisible();
  });

  it("says the categories could not load for any other failure", async () => {
    catalogue.error = { status: 500, message: "Internal Error" };
    await render(FoodCategoryInput, { id: "category", value: undefined, onchange: () => {} });

    await expect
      .element(
        page.getByText("Nocturne could not load the food categories. You can type a category.")
      )
      .toBeVisible();
  });
});
