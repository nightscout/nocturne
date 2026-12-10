import { describe, expect, it } from "vitest";
import { GlucoseStatus } from "@nocturne/api-client";
import { glucoseReadingText } from "./glucose-reading-text.svelte.js";

const reading = (
  status: GlucoseStatus | undefined,
  direction = "Flat",
  value: number | null = 142
) => ({
  value,
  direction,
  status,
});

describe("glucoseReadingText", () => {
  it.each([
    [GlucoseStatus.UrgentLow, "Very low"],
    [GlucoseStatus.Low, "Low"],
    [GlucoseStatus.InRange, "In range"],
    [GlucoseStatus.High, "High"],
    [GlucoseStatus.UrgentHigh, "Very high"],
  ])("names the %s range from the server status", (status, label) => {
    const text = glucoseReadingText(reading(status), "mg/dl", true);

    expect(text.rangeLabel).toBe(label);
    expect(text.announcement).toBe(`142 mg/dL, trend stable, ${label}`);
  });

  it("takes the range from the status, never from the value", () => {
    expect(
      glucoseReadingText(reading(GlucoseStatus.High, "Flat", 60), "mg/dl", true)
        .rangeLabel
    ).toBe("High");
  });

  it("speaks the value in the surface's units", () => {
    expect(
      glucoseReadingText(reading(GlucoseStatus.InRange), "mmol", true)
        .announcement
    ).toBe("7.9 mmol/L, trend stable, In range");
  });

  it.each([
    ["TripleUp", "rising extremely fast"],
    ["SingleUp", "rising"],
    ["FortyFiveDown", "falling slowly"],
    ["DoubleDown", "falling very fast"],
    ["NOT COMPUTABLE", "unknown"],
  ])("puts the %s direction in words", (direction, words) => {
    expect(
      glucoseReadingText(
        reading(GlucoseStatus.InRange, direction),
        "mg/dl",
        true
      ).announcement
    ).toContain(`trend ${words}`);
  });

  it("speaks a classified reading without a range when the status names none", () => {
    for (const status of [GlucoseStatus.Stale, GlucoseStatus.Unknown]) {
      const text = glucoseReadingText(reading(status), "mg/dl", true);
      expect(text.rangeLabel).toBeUndefined();
      expect(text.announcement).toBe("142 mg/dL, trend stable");
    }
  });

  it("says nothing until the server has classified the reading", () => {
    expect(glucoseReadingText(reading(undefined), "mg/dl", true)).toEqual({
      rangeLabel: undefined,
      announcement: "",
    });
  });

  it("never speaks two range words for a rate too fast to measure", () => {
    const { announcement } = glucoseReadingText(
      reading(GlucoseStatus.InRange, "RateOutOfRange"),
      "mg/dl",
      true
    );

    expect(announcement).toBe(
      "142 mg/dL, trend changing too fast to measure, In range"
    );
    expect(announcement.match(/range/gi)).toHaveLength(1);
  });

  it("says nothing for a reading that is not current or has no value", () => {
    expect(
      glucoseReadingText(reading(GlucoseStatus.High), "mg/dl", false)
    ).toEqual({
      rangeLabel: undefined,
      announcement: "",
    });
    expect(
      glucoseReadingText(
        reading(GlucoseStatus.High, "Flat", null),
        "mg/dl",
        true
      )
    ).toEqual({
      rangeLabel: undefined,
      announcement: "",
    });
  });
});
