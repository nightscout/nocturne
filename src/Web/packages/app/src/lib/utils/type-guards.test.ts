import { describe, expect, it } from "vitest";
import { isStringEnumMember, oneOfOr } from "./type-guards";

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

describe("isStringEnumMember", () => {
  const Mode = { Fast: "fast", Slow: "slow" } as const;

  it("accepts a member's value", () => {
    expect(isStringEnumMember(Mode, "slow")).toBe(true);
  });

  it("refuses a key name, a non-member and a non-string", () => {
    expect(isStringEnumMember(Mode, "Fast")).toBe(false);
    expect(isStringEnumMember(Mode, "medium")).toBe(false);
    expect(isStringEnumMember(Mode, undefined)).toBe(false);
  });
});
