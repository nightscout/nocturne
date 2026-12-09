import { describe, expect, it, vi } from "vitest";
import { duration, minutes } from "./format";

vi.mock("#lib/utils/formatting.js", () => ({ formatLocale: () => "en-US" }));

describe("minutes", () => {
  it("writes whole minutes with the locale's unit", () => {
    expect(minutes(75)).toBe("75 min");
    expect(minutes(4.6)).toBe("5 min");
  });
});

describe("duration", () => {
  it("writes minutes under an hour, and hours to one decimal place from an hour", () => {
    expect(duration(45)).toBe("45 min");
    expect(duration(60)).toBe("1 hr");
    expect(duration(150)).toBe("2.5 hr");
  });
});
