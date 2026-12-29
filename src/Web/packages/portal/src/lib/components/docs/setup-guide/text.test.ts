import { describe, expect, it } from "vitest";
import { product } from "./products.js";
import { stepText } from "./text.svelte.js";

describe("stepText", () => {
  it("names the product of the step", () => {
    expect(stepText("add-connector", product("dexcom").name)).toContain("add Dexcom");
    expect(stepText("create-app-token", product("loop").name)).toContain("API token for Loop");
  });
});
