import { describe, expect, it } from "vitest";
import { getMatchTypeDisplay } from "./compatibility-match.svelte";

describe("getMatchTypeDisplay", () => {
  it("reads a recognised value in short and long form with its colour", () => {
    expect(getMatchTypeDisplay(0)).toMatchObject({
      label: "Perfect",
      longLabel: "Perfect match",
      class: "bg-success/10 text-success",
    });
    expect(getMatchTypeDisplay(7)).toMatchObject({
      label: "Error",
      longLabel: "Comparison error",
      class: "bg-destructive/10 text-destructive",
    });
  });

  it("reads every recognised value, each with its own long label", () => {
    const longLabels = [0, 1, 2, 3, 4, 5, 6, 7].map(
      (value) => getMatchTypeDisplay(value).longLabel
    );
    expect(longLabels).toEqual([
      "Perfect match",
      "Minor differences",
      "Major differences",
      "Critical differences",
      "Nightscout missing",
      "Nocturne missing",
      "Both missing",
      "Comparison error",
    ]);
    expect([4, 5, 6].map((value) => getMatchTypeDisplay(value).label)).toEqual([
      "NS missing",
      "Nocturne missing",
      "Both missing",
    ]);
  });

  it("reports an absent or unrecognised value as unknown, never as a pass", () => {
    for (const value of [undefined, 99, -1]) {
      const display = getMatchTypeDisplay(value);
      expect(display.label).toBe("Unknown");
      expect(display.class).not.toContain("success");
    }
  });
});
