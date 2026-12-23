import { describe, expect, it } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import Syringe from "@lucide/svelte/icons/syringe";
import SupplyCategory from "./supply-category.svelte";
import { categories } from "./packing-config";

describe("SupplyCategory", () => {
  it("names the category and each supply in it", async () => {
    const insulin = categories.find((c) => c.id === "insulin")!;
    await render(SupplyCategory, {
      config: insulin,
      icon: Syringe,
      tripDays: 7,
      avgTdd: 40,
      renewalIntervals: [],
      itemStates: insulin.items.map((item) => ({
        enabled: item.defaultEnabled,
        quantity: 1,
      })),
    });

    await expect.element(page.getByText("Insulin").first()).toBeVisible();
    await expect.element(page.getByText("Rapid-acting pens/vials")).toBeVisible();
    await expect.element(page.getByText("Pump cartridges/reservoirs")).toBeVisible();
  });
});
