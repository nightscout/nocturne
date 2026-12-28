import { describe, expect, it } from "vitest";
import { SensorRangeSide, type EventMetrics, type LoopAnalysisAggregate } from "#lib/api/index.js";
import { meanText, percentileText } from "./aggregate-text.js";
import { eventMetricText, metricDefinitions } from "./event-labels.svelte.js";
import type { EventMetricKey } from "./event-response-view.js";

const format = (v: number) => `${v} mg/dL`;
const spread = { p10: 90, p50: 401, mean: 250 } satisfies LoopAnalysisAggregate;

describe("the text of a spread", () => {
  it("is a word with no unit for a percentile that is a stand-in, and the number for the others", () => {
    const high = { ...spread, outsideSensorRange: { p50: SensorRangeSide.Above } };
    expect(percentileText(high, "p50", format)).toBe("HIGH");
    expect(percentileText(high, "p10", format)).toBe("90 mg/dL");
  });

  it("marks the percentiles and the mean each by their own flag", () => {
    expect(percentileText(spread, "p50", format)).toBe("401 mg/dL");
    expect(meanText(spread, format)).toBe("250 mg/dL");
    const mean = { ...spread, meanIsEstimate: true };
    expect(percentileText(mean, "p50", format)).toBe("401 mg/dL");
    expect(meanText(mean, format)).toBe("≈250 mg/dL");
    const change = { ...spread, percentilesAreEstimates: true };
    expect(percentileText(change, "p50", format)).toBe("≈401 mg/dL");
    expect(meanText(change, format)).toBe("250 mg/dL");
  });
});

describe("the text of one event's figure", () => {
  const text = (key: EventMetricKey, metrics: EventMetrics) =>
    eventMetricText(
      metricDefinitions().find((m) => m.key === key)!,
      metrics
    );

  it.each<[EventMetricKey, EventMetrics]>([
    ["startGlucose", { startGlucose: 39, startOutsideSensorRange: SensorRangeSide.Below }],
    ["glucoseAt2Hours", { glucoseAt2Hours: 39, at2HoursOutsideSensorRange: SensorRangeSide.Below }],
    ["glucoseAt4Hours", { glucoseAt4Hours: 39, at4HoursOutsideSensorRange: SensorRangeSide.Below }],
    ["nadir", { nadir: 39, nadirOutsideSensorRange: SensorRangeSide.Below }],
  ])("reads LOW for a %s that is a stand-in, and the number for a measured one", (key, metrics) => {
    expect(text(key, metrics)).toBe("LOW");
    expect(text(key, { [key]: 39 })).toBe("39 mg/dL");
  });

  it.each<[EventMetricKey, EventMetrics, string]>([
    ["peakRise", { peakRise: 65, peakRiseIsEstimate: true }, "+65 mg/dL"],
    ["drop", { drop: 65, dropIsEstimate: true }, "65 mg/dL"],
    ["dropPerUnit", { dropPerUnit: 65, dropIsEstimate: true }, "65 mg/dL/U"],
  ])("marks a %s taken from a stand-in", (key, metrics, shown) => {
    expect(text(key, metrics)).toBe(`≈${shown}`);
    expect(text(key, { [key]: 65 })).toBe(shown);
  });

  it("marks no figure that is missing", () => {
    expect(text("dropPerUnit", { drop: 65, dropIsEstimate: true })).toBe("–");
  });
});
