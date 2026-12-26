import { describe, it, expect } from "vitest";
import { GlucoseStatus } from "@nocturne/api-client";
import {
  glucoseStatusStyles,
  getGlucoseStatusClass,
  getGlucoseStatusColor,
  getGlucoseTileVariant,
  getGlucoseVariantProperty,
  glucoseTextColor,
} from "./glucose-status";
import { glucoseTileVariant } from "@nocturne/ui/glucose";

describe("glucoseStatusStyles", () => {
  it("maps every GlucoseStatus value", () => {
    for (const status of Object.values(GlucoseStatus)) {
      expect(glucoseStatusStyles[status]).toBeDefined();
    }
  });
});

describe("getGlucoseStatusClass", () => {
  it("falls back to the Unknown style for an unrecognized status string", () => {
    expect(getGlucoseStatusClass("SomethingNew" as GlucoseStatus)).toEqual(
      glucoseStatusStyles[GlucoseStatus.Unknown]
    );
  });

  it("falls back to the Unknown style for undefined", () => {
    expect(getGlucoseStatusClass(undefined)).toEqual(glucoseStatusStyles[GlucoseStatus.Unknown]);
  });

  it("returns the mapped style for a known status", () => {
    expect(getGlucoseStatusClass(GlucoseStatus.Low)).toEqual(
      glucoseStatusStyles[GlucoseStatus.Low]
    );
  });
});

describe("the text colour of a reading", () => {
  it.each([
    [GlucoseStatus.UrgentLow, "text-glucose-very-low-text"],
    [GlucoseStatus.Low, "text-glucose-low-text"],
    [GlucoseStatus.InRange, "text-glucose-in-range-text"],
    [GlucoseStatus.High, "text-glucose-high-text"],
    [GlucoseStatus.UrgentHigh, "text-glucose-very-high-text"],
    [GlucoseStatus.Stale, "text-muted-foreground"],
    [GlucoseStatus.Unknown, "text-muted-foreground"],
    [undefined, "text-muted-foreground"],
  ])("for status %s is %s", (status, color) => {
    expect(getGlucoseStatusClass(status)).toBe(color);
  });
});

describe("getGlucoseTileVariant", () => {
  it.each([
    [GlucoseStatus.UrgentLow, "very-low"],
    [GlucoseStatus.Low, "low"],
    [GlucoseStatus.InRange, "in-range"],
    [GlucoseStatus.High, "high"],
    [GlucoseStatus.UrgentHigh, "very-high"],
    [GlucoseStatus.Stale, "neutral"],
    [GlucoseStatus.Unknown, "neutral"],
  ])("maps %s to %s", (status, variant) => {
    expect(getGlucoseTileVariant(status)).toBe(variant);
  });

  it("is neutral for a missing status or one this build does not know", () => {
    expect(getGlucoseTileVariant(undefined)).toBe("neutral");
    expect(getGlucoseTileVariant("SomethingNew" as GlucoseStatus)).toBe("neutral");
  });
});

describe("getGlucoseVariantProperty", () => {
  it.each([
    ["very-low", "--glucose-very-low"],
    ["low", "--glucose-low"],
    ["in-range", "--glucose-in-range"],
    ["high", "--glucose-high"],
    ["very-high", "--glucose-very-high"],
  ] as const)("names the custom property of %s", (variant, property) => {
    expect(getGlucoseVariantProperty(variant)).toBe(property);
  });

  it("names none for the neutral fill", () => {
    expect(getGlucoseVariantProperty("neutral")).toBeUndefined();
  });
});

describe("getGlucoseStatusColor", () => {
  it.each([
    [GlucoseStatus.UrgentLow, "var(--glucose-very-low)"],
    [GlucoseStatus.Low, "var(--glucose-low)"],
    [GlucoseStatus.InRange, "var(--glucose-in-range)"],
    [GlucoseStatus.High, "var(--glucose-high)"],
    [GlucoseStatus.UrgentHigh, "var(--glucose-very-high)"],
  ])("colours %s as its tile is filled", (status, color) => {
    expect(getGlucoseStatusColor(status)).toBe(color);
  });

  it("has no colour for the neutral fill", () => {
    expect(getGlucoseStatusColor(GlucoseStatus.Stale)).toBeUndefined();
    expect(getGlucoseStatusColor(GlucoseStatus.Unknown)).toBeUndefined();
    expect(getGlucoseStatusColor(undefined)).toBeUndefined();
    expect(getGlucoseStatusColor("SomethingNew" as GlucoseStatus)).toBeUndefined();
  });
});

describe("glucoseTextColor", () => {
  it("takes the text grade of a range's fill", () => {
    expect(glucoseTextColor("var(--glucose-very-low)")).toBe("var(--glucose-very-low-text)");
    expect(glucoseTextColor("var(--glucose-in-range)")).toBe("var(--glucose-in-range-text)");
  });

  it("leaves a colour that names no range", () => {
    expect(glucoseTextColor("var(--muted-foreground)")).toBe("var(--muted-foreground)");
  });
});

describe("glucoseTileVariant", () => {
  it("maps a status string from a surface with no generated client", () => {
    expect(glucoseTileVariant("High")).toBe("high");
  });

  it("is neutral for an unknown string, including an Object prototype key", () => {
    expect(glucoseTileVariant("SomethingNew")).toBe("neutral");
    expect(glucoseTileVariant("toString")).toBe("neutral");
    expect(glucoseTileVariant(null)).toBe("neutral");
  });
});
