import { describe, expect, it } from "vitest";
import { getMealNameForTime } from "./meal-time-labels.svelte";

const at = (hour: number) => new Date(Date.UTC(2026, 0, 15, hour));

describe("getMealNameForTime", () => {
  it.each([
    [5, "Breakfast"],
    [10, "Breakfast"],
    [11, "Lunch"],
    [15, "Snack"],
    [17, "Dinner"],
    [21, "Late Night"],
    [23, "Late Night"],
    [0, "Late Night"],
    [4, "Late Night"],
  ])("names hour %i %s", (hour, name) => {
    expect(getMealNameForTime(at(hour), "UTC")).toBe(name);
  });

  it("reads the hour on the clock of the zone", () => {
    expect(getMealNameForTime(at(23), "Asia/Tokyo")).toBe("Breakfast");
    expect(getMealNameForTime(at(23), "America/New_York")).toBe("Dinner");
  });
});
