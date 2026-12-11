import { describe, expect, it } from "vitest";
import { makeHourlyProfile } from "./people-fixtures.js";
import {
  PROFILE_Y_DOMAIN,
  asEndOfDay,
  convertedRuns,
  edgeLabels,
  lowMarks,
  profileDomain,
  profileRuns,
  reachedSpans,
  spreadApart,
  zoneSpans,
} from "./review-profile.js";

const THRESHOLDS = { veryLow: 54, low: 70, high: 180, veryHigh: 250, sufficientWear: 70 };

function flat(value: number): number[] {
  return Array.from({ length: 24 }, () => value);
}

describe("the glucose by hour of a review row", () => {
  it("draws every hour and midnight again at 24, held inside the drawn span", () => {
    const [run, ...rest] = profileRuns(makeHourlyProfile());
    expect(rest).toHaveLength(0);
    expect(run.map((point) => point.hour)).toEqual(Array.from({ length: 25 }, (_, hour) => hour));
    expect(run[3].p5).toBe(48);
    expect(run[18].p95).toBe(PROFILE_Y_DOMAIN[1]);
    expect(run[24]).toEqual({ ...run[0], hour: 24 });
  });

  it("leaves a gap at an hour without percentiles", () => {
    const p50 = makeHourlyProfile().p50!.map((value, hour) =>
      hour === 5 || hour === 6 ? undefined : value
    );
    const runs = profileRuns(makeHourlyProfile({ p50 }));
    expect(runs.map((run) => [run[0].hour, run.at(-1)!.hour])).toEqual([
      [0, 4],
      [7, 24],
    ]);
  });

  it("does not repeat midnight when midnight has no percentiles", () => {
    const p5 = makeHourlyProfile().p5!.map((value, hour) => (hour === 0 ? undefined : value));
    const runs = profileRuns(makeHourlyProfile({ p5 }));
    expect(runs).toHaveLength(1);
    expect(runs[0][0].hour).toBe(1);
    expect(runs[0].at(-1)!.hour).toBe(23);
  });

  it("marks each hour whose 5th percentile or median is below the low threshold", () => {
    const marks = lowMarks(profileRuns(makeHourlyProfile()), makeHourlyProfile());
    expect(marks).toEqual([
      { hour: 3, value: 48 },
      { hour: 3, value: 65 },
    ]);
  });

  it("marks only the hours the API states, whatever the figures read", () => {
    const profile = makeHourlyProfile({ lowP5Hours: [5], lowMedianHours: [] });
    expect(lowMarks(profileRuns(profile), profile)).toEqual([{ hour: 5, value: 70 }]);
  });

  it("marks midnight at both ends of the day", () => {
    const profile = makeHourlyProfile({ lowP5Hours: [0], lowMedianHours: [] });
    expect(lowMarks(profileRuns(profile), profile)).toEqual([
      { hour: 0, value: 70 },
      { hour: 24, value: 70 },
    ]);
  });

  it("has nothing to draw for a profile with no hour", () => {
    expect(profileRuns({ p5: [], p25: [], p50: [], p75: [], p95: [] })).toEqual([]);
  });

  it("grows the span of a profile read on its own to hold its highest 95th percentile", () => {
    expect(profileDomain(makeHourlyProfile())).toEqual([PROFILE_Y_DOMAIN[0], 320]);
    expect(profileDomain({ p95: [200, undefined] })).toEqual(PROFILE_Y_DOMAIN);
    const [run] = profileRuns(makeHourlyProfile(), profileDomain(makeHourlyProfile()));
    expect(run[18].p95).toBe(320);
  });

  it("states every figure of the runs in another unit and keeps the hours", () => {
    const [run] = convertedRuns(profileRuns(makeHourlyProfile()), (mgdl) => mgdl / 10);
    expect(run[3]).toEqual({ hour: 3, p5: 4.8, p25: 10, p50: 6.5, p75: 18, p95: 24 });
    expect(run).toHaveLength(25);
  });
});

describe("the end of the day on a profile's axis", () => {
  it("names midnight 24:00 on a 24-hour clock", () => {
    expect(asEndOfDay("00:00")).toBe("24:00");
    expect(asEndOfDay("0:00")).toBe("24:00");
    expect(asEndOfDay("00")).toBe("24");
  });

  it("leaves a 12-hour label as it is", () => {
    expect(asEndOfDay("12 AM")).toBe("12 AM");
    expect(asEndOfDay("12am")).toBe("12am");
  });
});

describe("the glucose ranges of a profile", () => {
  it("cuts the drawn span at each edge the review states, lowest range first", () => {
    expect(zoneSpans(THRESHOLDS, [40, 300])).toEqual([
      { zone: "very-low", from: 40, to: 54 },
      { zone: "low", from: 54, to: 70 },
      { zone: "in-range", from: 70, to: 180 },
      { zone: "high", from: 180, to: 250 },
      { zone: "very-high", from: 250, to: 300 },
    ]);
  });

  it("leaves out a range that has no height inside the span", () => {
    expect(zoneSpans(THRESHOLDS, [60, 200]).map((span) => span.zone)).toEqual([
      "low",
      "in-range",
      "high",
    ]);
  });

  it("is one span of no named range when the review does not state an edge", () => {
    expect(zoneSpans({ low: 70, high: 180 }, [40, 300])).toEqual([
      { zone: "unknown", from: 40, to: 300 },
    ]);
  });

  it("keeps only the ranges a figure of the profile lies in", () => {
    const spans = zoneSpans(THRESHOLDS, [40, 300]);
    const inRange = profileRuns({
      p5: flat(90),
      p25: flat(100),
      p50: flat(120),
      p75: flat(140),
      p95: flat(170),
    });
    expect(reachedSpans(spans, inRange).map((span) => span.zone)).toEqual(["in-range"]);
    expect(reachedSpans(spans, profileRuns(makeHourlyProfile())).map((span) => span.zone)).toEqual([
      "very-low",
      "low",
      "in-range",
      "high",
      "very-high",
    ]);
    expect(reachedSpans(spans, [])).toEqual([]);
  });
});

describe("the percentile names at the right edge of a profile", () => {
  it("names each percentile at the last hour drawn, highest first", () => {
    expect(edgeLabels(profileRuns(makeHourlyProfile()))).toEqual([
      { percentile: "p95", value: 240 },
      { percentile: "p75", value: 180 },
      { percentile: "p50", value: 140 },
      { percentile: "p25", value: 100 },
      { percentile: "p5", value: 70 },
    ]);
    expect(edgeLabels([])).toEqual([]);
  });

  it("leaves positions that are already apart where they are", () => {
    expect(spreadApart([10, 40, 80], 11, 0, 100)).toEqual([10, 40, 80]);
  });

  it("moves positions that are too close apart, in their order", () => {
    expect(spreadApart([10, 12, 14], 11, 0, 100)).toEqual([10, 21, 32]);
  });

  it("moves positions back inside the far end when they would pass it", () => {
    expect(spreadApart([80, 95, 99], 11, 0, 100)).toEqual([78, 89, 100]);
  });

  it("keeps the first position inside the near end", () => {
    expect(spreadApart([-5, 30], 11, 0, 100)).toEqual([0, 30]);
  });
});
