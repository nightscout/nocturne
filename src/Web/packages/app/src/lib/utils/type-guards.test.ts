import { describe, expect, it } from "vitest";
import { oneOfOr } from "./type-guards";

describe("oneOfOr", () => {
  const FONTS = ["system", "serif", "mono"] as const;

  it("keeps a value that is one of the list", () => {
    expect(oneOfOr(FONTS, "serif", "system")).toBe("serif");
  });

  it("falls back for a value that is not, or none", () => {
    expect(oneOfOr(FONTS, "comic", "system")).toBe("system");
    expect(oneOfOr(FONTS, undefined, "system")).toBe("system");
  });
});
