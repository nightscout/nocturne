import type { TenantReviewHourlyProfile, TenantReviewThresholds } from "@nocturne/api-client";

/** The glucose span, in mg/dL, a row's profile draws: a figure outside it is drawn at its edge. */
export const PROFILE_Y_DOMAIN: [number, number] = [40, 300];

/** One hour of a profile as drawn: its percentiles, held inside the drawn span. */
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

/** The percentiles a profile states, highest first: the order they end in at the right edge. */
export const PERCENTILES_HIGHEST_FIRST = ["p95", "p75", "p50", "p25", "p5"] as const;

export type Percentile = (typeof PERCENTILES_HIGHEST_FIRST)[number];

/**
 * The span, in mg/dL, a profile read on its own draws: {@link PROFILE_Y_DOMAIN}, grown to hold the
 * highest 95th percentile, which the row's span would draw flat at its edge.
 */
export function profileDomain(profile: TenantReviewHourlyProfile): [number, number] {
  const highest = Math.max(PROFILE_Y_DOMAIN[1], ...(profile.p95 ?? []).map((value) => value ?? 0));
  return [PROFILE_Y_DOMAIN[0], highest];
}

/**
 * The hours of a profile as runs of hours that each have every percentile, so an hour without one
 * is a gap. Midnight is drawn again at 24, so the profile spans the whole day. Each figure is held
 * inside `domain`, both in mg/dL.
 */
export function profileRuns(
  profile: TenantReviewHourlyProfile,
  domain: [number, number] = PROFILE_Y_DOMAIN
): ProfilePoint[][] {
  const held = (value: number) => Math.min(Math.max(value, domain[0]), domain[1]);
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
    run.push({
      hour: at,
      p5: held(p5),
      p25: held(p25),
      p50: held(p50),
      p75: held(p75),
      p95: held(p95),
    });
  }
  if (run.length > 0) runs.push(run);
  return runs;
}

/** The runs with every figure in another unit, as `convert` states it. */
export function convertedRuns(
  runs: ProfilePoint[][],
  convert: (mgdl: number) => number
): ProfilePoint[][] {
  return runs.map((run) =>
    run.map((point) => ({
      hour: point.hour,
      p5: convert(point.p5),
      p25: convert(point.p25),
      p50: convert(point.p50),
      p75: convert(point.p75),
      p95: convert(point.p95),
    }))
  );
}

/**
 * A mark at each hour the API states the 5th percentile or the median is below range, at the figure
 * as drawn.
 */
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

/**
 * Midnight's label as the end of the day: "00:00" as "24:00". A 12-hour label has no other name for
 * it, so it stays.
 */
export function asEndOfDay(midnight: string): string {
  return midnight.replace(/^0?0(?=\D|$)/, "24");
}

/**
 * A glucose range of the review, or `unknown` where the review states no edges to tell the ranges
 * apart.
 */
export type ProfileZone = "very-low" | "low" | "in-range" | "high" | "very-high" | "unknown";

/** The part of the drawn span one range covers, in the unit of the edges. */
export interface ZoneSpan {
  zone: ProfileZone;
  from: number;
  to: number;
}

/**
 * The drawn span cut at the edges the review states, lowest range first, in the unit of
 * `thresholds` and `domain`. A range with no height inside the span is left out. One `unknown` span
 * when an edge is not stated.
 */
export function zoneSpans(
  thresholds: TenantReviewThresholds,
  domain: [number, number]
): ZoneSpan[] {
  const { veryLow, low, high, veryHigh } = thresholds;
  if (veryLow == null || low == null || high == null || veryHigh == null) {
    return [{ zone: "unknown", from: domain[0], to: domain[1] }];
  }
  const held = (value: number) => Math.min(Math.max(value, domain[0]), domain[1]);
  const edges = [domain[0], held(veryLow), held(low), held(high), held(veryHigh), domain[1]];
  const zones: ProfileZone[] = ["very-low", "low", "in-range", "high", "very-high"];
  const spans: ZoneSpan[] = [];
  for (const [index, zone] of zones.entries()) {
    if (edges[index + 1] > edges[index])
      spans.push({ zone, from: edges[index], to: edges[index + 1] });
  }
  return spans;
}

/** The spans a figure of the runs lies in, so a range the profile never reaches is not drawn. */
export function reachedSpans(spans: ZoneSpan[], runs: ProfilePoint[][]): ZoneSpan[] {
  const points = runs.flat();
  if (points.length === 0) return [];
  const lowest = Math.min(...points.map((point) => point.p5));
  const highest = Math.max(...points.map((point) => point.p95));
  const reached: ZoneSpan[] = [];
  for (const span of spans) {
    if (span.to >= lowest && span.from <= highest) reached.push(span);
  }
  return reached;
}

/** A percentile's name at the right edge of a profile: where its line ends. */
export interface EdgeLabel {
  percentile: Percentile;
  value: number;
}

/** Each percentile at the last hour drawn, highest first. */
export function edgeLabels(runs: ProfilePoint[][]): EdgeLabel[] {
  const last = runs.at(-1)?.at(-1);
  if (!last) return [];
  return PERCENTILES_HIGHEST_FIRST.map((percentile) => ({ percentile, value: last[percentile] }));
}

/**
 * Positions along an axis, in the order given, moved apart so that each is at least `gap` after the
 * one before and none is outside `min` to `max` while they fit between the two.
 */
export function spreadApart(positions: number[], gap: number, min: number, max: number): number[] {
  const spread: number[] = [];
  for (const position of positions) {
    const floor = spread.length > 0 ? spread[spread.length - 1] + gap : min;
    spread.push(Math.max(position, floor));
  }
  let ceiling = max;
  for (let i = spread.length - 1; i >= 0 && spread[i] > ceiling; i--) {
    spread[i] = ceiling;
    ceiling -= gap;
  }
  return spread;
}
