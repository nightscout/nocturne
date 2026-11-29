import type { TenantReviewHourlyProfile } from "@nocturne/api-client";

/** The glucose span, in mg/dL, a row's profile draws: a figure outside it is drawn at its edge. */
export const PROFILE_Y_DOMAIN: [number, number] = [40, 300];

/** One hour of a profile as drawn: its percentiles in mg/dL, held inside {@link PROFILE_Y_DOMAIN}. */
export interface ProfilePoint {
  hour: number;
  p5: number;
  p25: number;
  p50: number;
  p75: number;
  p95: number;
}

/** A point of a profile below the low threshold: an hour and the figure there, as drawn. */
export interface LowMark {
  hour: number;
  value: number;
}

function held(value: number): number {
  return Math.min(Math.max(value, PROFILE_Y_DOMAIN[0]), PROFILE_Y_DOMAIN[1]);
}

/**
 * The hours of a profile as runs of hours that each have every percentile, so an hour without one is a gap. Midnight is
 * drawn again at 24, so the profile spans the whole day.
 */
export function profileRuns(profile: TenantReviewHourlyProfile): ProfilePoint[][] {
  const runs: ProfilePoint[][] = [];
  let run: ProfilePoint[] = [];
  for (let at = 0; at <= 24; at++) {
    const hour = at % 24;
    const p5 = profile.p5?.[hour];
    const p25 = profile.p25?.[hour];
    const p50 = profile.p50?.[hour];
    const p75 = profile.p75?.[hour];
    const p95 = profile.p95?.[hour];
    if (p5 == null || p25 == null || p50 == null || p75 == null || p95 == null) {
      if (run.length > 0) runs.push(run);
      run = [];
      continue;
    }
    run.push({ hour: at, p5: held(p5), p25: held(p25), p50: held(p50), p75: held(p75), p95: held(p95) });
  }
  if (run.length > 0) runs.push(run);
  return runs;
}

/** A mark at each hour the API states the 5th percentile or the median is below range, at the figure as drawn. */
export function lowMarks(runs: ProfilePoint[][], profile: TenantReviewHourlyProfile): LowMark[] {
  const lowP5 = new Set(profile.lowP5Hours ?? []);
  const lowMedian = new Set(profile.lowMedianHours ?? []);
  const marks: LowMark[] = [];
  for (const run of runs) {
    for (const point of run) {
      const hour = point.hour % 24;
      if (lowP5.has(hour)) marks.push({ hour: point.hour, value: point.p5 });
      if (lowMedian.has(hour)) marks.push({ hour: point.hour, value: point.p50 });
    }
  }
  return marks;
}
