import { describe, expect, it } from "vitest";
import { makeHourlyProfile } from "./people-fixtures.js";
import { PROFILE_Y_DOMAIN, lowMarks, profileRuns } from "./review-profile.js";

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
    const p50 = makeHourlyProfile().p50!.map((value, hour) => (hour === 5 || hour === 6 ? undefined : value));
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
});
