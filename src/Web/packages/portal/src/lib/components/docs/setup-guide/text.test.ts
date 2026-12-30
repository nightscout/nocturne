import { describe, expect, it } from "vitest";
import { planFor } from "./plan.js";
import { PRODUCTS } from "./products.js";
import { limitText, needText, stepText } from "./text.svelte.js";

// The wording is free to change. These say only that a label is there, and that it can tell two
// products apart.
describe("the labels", () => {
  it("name every step, need and limit of a product", () => {
    for (const { name, steps, needs, limits } of PRODUCTS) {
      expect(name).not.toBe("");
      for (const kind of steps) expect(stepText(kind, name)).not.toBe("");
      for (const need of needs) expect(needText(need, name)).not.toBe("");
      for (const limit of limits) expect(limitText(limit)).not.toBe("");
    }
  });

  it("name the product in a step that several products have", () => {
    const kinds = PRODUCTS.flatMap(({ steps }) => [...new Set(steps)]);
    const shared = new Set(kinds.filter((kind, index) => kinds.indexOf(kind) !== index));
    const setup = planFor({ start: "new", hosting: "hosted", sensor: "dexcom-g7" });
    for (const { kind, product } of setup.chapters.flatMap(({ steps }) => steps)) {
      if (product && kind !== "check-glucose") shared.add(kind);
    }
    expect(shared.size).toBeGreaterThan(5);
    for (const kind of shared) expect(stepText(kind, "One")).not.toBe(stepText(kind, "Two"));
  });
});
