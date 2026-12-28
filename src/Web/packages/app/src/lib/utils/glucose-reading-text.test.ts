import { describe, expect, it } from "vitest";
import { GlucoseStatus, SensorRangeSide } from "@nocturne/api-client";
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
  ])("speaks the %s range from the server status", (status, label) => {
    const text = glucoseReadingText(reading(status), "mg/dl", true);

    expect(text.announcement).toBe(`142 mg/dL, trend stable, ${label}`);
  });

  it.each([
    [SensorRangeSide.Below, "Below the range of the sensor, Very low"],
    [SensorRangeSide.Above, "Above the range of the sensor, Very low"],
  ])("speaks the side of the sensor's range, not the stand-in value: %s", (side, spoken) => {
    expect(
      glucoseReadingText(
        { ...reading(GlucoseStatus.UrgentLow), outsideSensorRange: side },
        "mg/dl",
        true
      ).announcement
    ).toBe(spoken);
  });

  it("speaks a trend that is not flat beside the side of the sensor's range", () => {
    expect(
      glucoseReadingText(
        {
          ...reading(GlucoseStatus.UrgentHigh, "SingleUp"),
          outsideSensorRange: SensorRangeSide.Above,
        },
        "mg/dl",
        true
      ).announcement
    ).toBe("Above the range of the sensor, trend rising, Very high");
  });

  it("takes the range from the status, never from the value", () => {
    expect(
      glucoseReadingText(reading(GlucoseStatus.High, "Flat", 60), "mg/dl", true).announcement
    ).toBe("60 mg/dL, trend stable, High");
  });

  it("speaks the value in the surface's units", () => {
    expect(glucoseReadingText(reading(GlucoseStatus.InRange), "mmol", true).announcement).toBe(
      "7.9 mmol/L, trend stable, In range"
    );
  });

  it.each([
    ["TripleUp", "rising extremely fast"],
    ["SingleUp", "rising"],
    ["FortyFiveDown", "falling slowly"],
    ["DoubleDown", "falling very fast"],
    ["NOT COMPUTABLE", "unknown"],
  ])("puts the %s direction in words", (direction, words) => {
    expect(
      glucoseReadingText(reading(GlucoseStatus.InRange, direction), "mg/dl", true).announcement
    ).toContain(`trend ${words}`);
  });

  it("speaks a classified reading without a range when the status names none", () => {
    for (const status of [GlucoseStatus.Stale, GlucoseStatus.Unknown]) {
      const text = glucoseReadingText(reading(status), "mg/dl", true);
      expect(text.announcement).toBe("142 mg/dL, trend stable");
    }
  });

  it("says nothing until the server has classified the reading", () => {
    expect(glucoseReadingText(reading(undefined), "mg/dl", true)).toEqual({
      announcement: "",
    });
  });

  it("never speaks two range words for a rate too fast to measure", () => {
    const { announcement } = glucoseReadingText(
      reading(GlucoseStatus.InRange, "RateOutOfRange"),
      "mg/dl",
      true
    );

    expect(announcement).toBe("142 mg/dL, trend changing too fast to measure, In range");
    expect(announcement.match(/range/gi)).toHaveLength(1);
  });

  it("says nothing for a reading that is not current or has no value", () => {
    expect(glucoseReadingText(reading(GlucoseStatus.High), "mg/dl", false)).toEqual({
      announcement: "",
    });
    expect(glucoseReadingText(reading(GlucoseStatus.High, "Flat", null), "mg/dl", true)).toEqual({
      announcement: "",
    });
  });
});
