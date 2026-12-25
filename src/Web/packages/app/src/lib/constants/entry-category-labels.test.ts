import { describe, expect, it } from "vitest";
import { categoriesNamed } from "./entry-category-labels.svelte";

describe("categoriesNamed", () => {
  it("finds the categories whose shown name holds the search, in any letter case", () => {
    expect(categoriesNamed(" INSUL ")).toEqual(["bolus"]);
    expect(categoriesNamed("in")).toEqual(["bolus", "basalInjection"]);
    expect(categoriesNamed("walk")).toEqual([]);
  });

  it("finds none for a blank search", () => {
    expect(categoriesNamed("")).toEqual([]);
    expect(categoriesNamed("  ")).toEqual([]);
  });
});
