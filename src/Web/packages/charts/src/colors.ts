/**
 * Chart color utilities for resolving backend ChartColor enum values to CSS variables ChartColor
 * enum values are kebab-case strings that match CSS custom property names
 */
import { LineColorMode, type ChartColor } from "./enums.js";
import type { ChartThresholds } from "./thresholds.js";

/** Which colours the glucose ranges are drawn in: the theme's own, or the distinct set. */
export type GlucoseRangePalette = "theme" | "clarity";

/**
 * Resolve a ChartColor enum value to a CSS variable reference e.g. "glucose-in-range" →
 * "var(--glucose-in-range)"
 */
export function resolveChartColor(color: ChartColor | string): string {
  return `var(--${color})`;
}

/**
 * The four cut-points between the five discrete colour buckets (very-low / low / in-range / high /
 * very-high), in mg/dL.
 */
export type GlucoseThresholds = Pick<ChartThresholds, "low" | "high" | "veryLow" | "veryHigh">;

/** The one colour every reading is drawn in while the person's thresholds are not known. */
export const GLUCOSE_NEUTRAL_COLOR = "var(--muted-foreground)";

/**
 * Get glucose color based on mg/dL value and thresholds This stays on the frontend as it's a
 * display concern (threshold-based coloring per point)
 */
export function getGlucoseColor(sgvMgdl: number, thresholds: GlucoseThresholds | null): string {
  if (thresholds === null) return GLUCOSE_NEUTRAL_COLOR;
  if (sgvMgdl < thresholds.veryLow) return "var(--glucose-very-low)";
  if (sgvMgdl < thresholds.low) return "var(--glucose-low)";
  if (sgvMgdl <= thresholds.high) return "var(--glucose-in-range)";
  if (sgvMgdl <= thresholds.veryHigh) return "var(--glucose-high)";
  return "var(--glucose-very-high)";
}

/**
 * Anchor stops for the continuous glucose spectrum. [mgdl, hue, chroma, lightness] in oklch space.
 *
 * The theme palette's continuous colour. Like the range blend ({@link getGlucoseRangeBlend}) and the
 * heatmap fill, it is a documented exception to the "backend computes colours" rule because the
 * blend is presentation, not categorisation.
 */
const SPECTRUM_STOPS: ReadonlyArray<readonly [number, number, number, number]> = [
  [40, 25, 0.22, 0.58],
  [55, 40, 0.2, 0.62],
  [70, 85, 0.18, 0.78],
  [90, 150, 0.16, 0.74],
  [120, 175, 0.15, 0.72],
  [150, 200, 0.16, 0.72],
  [180, 235, 0.17, 0.7],
  [220, 275, 0.18, 0.65],
  [260, 310, 0.2, 0.62],
  [320, 340, 0.22, 0.58],
];

export const GLUCOSE_SPECTRUM_ANCHORS: ReadonlyArray<number> = SPECTRUM_STOPS.map((s) => s[0]);

/**
 * Continuous colour at `mgdl`. With `range` (see {@link distinctRangeStops}) the range palette's
 * colours are blended at their thresholds; without it, the oklch spectrum below. Clamps below and
 * above the end anchors either way.
 */
export function getGlucoseColorContinuous(
  mgdl: number,
  range?: ReadonlyArray<GlucoseColorStop>
): string {
  if (range) return getGlucoseRangeBlend(mgdl, range);
  return getGlucoseSpectrumColor(mgdl);
}

function getGlucoseSpectrumColor(mgdl: number): string {
  const first = SPECTRUM_STOPS[0];
  const last = SPECTRUM_STOPS[SPECTRUM_STOPS.length - 1];
  let lo = first;
  let hi = last;

  if (mgdl <= first[0]) {
    lo = hi = first;
  } else if (mgdl >= last[0]) {
    lo = hi = last;
  } else {
    for (let i = 0; i < SPECTRUM_STOPS.length - 1; i++) {
      if (mgdl >= SPECTRUM_STOPS[i][0] && mgdl <= SPECTRUM_STOPS[i + 1][0]) {
        lo = SPECTRUM_STOPS[i];
        hi = SPECTRUM_STOPS[i + 1];
        break;
      }
    }
  }

  const t = lo[0] === hi[0] ? 0 : (mgdl - lo[0]) / (hi[0] - lo[0]);
  let h0 = lo[1];
  let h1 = hi[1];
  if (Math.abs(h1 - h0) > 180) {
    if (h1 > h0) h0 += 360;
    else h1 += 360;
  }
  const h = (h0 + (h1 - h0) * t) % 360;
  const c = lo[2] + (hi[2] - lo[2]) * t;
  const l = lo[3] + (hi[3] - lo[3]) * t;
  return `oklch(${l.toFixed(3)} ${c.toFixed(3)} ${h.toFixed(2)})`;
}

/**
 * Anchors of the year-overview heatmap ramp: [mgdl, theme variable]. Ordered low to high, and kept
 * in step with `--glucose-heatmap-*`, which owns the colours.
 *
 * Distinct from SPECTRUM_STOPS above: this ramp runs blue-low to red-high, where the glucose chart
 * runs red-low to blue-high in step with the `--glucose-*` buckets.
 */
const GLUCOSE_HEATMAP_STOPS: ReadonlyArray<readonly [number, string]> = [
  [40, "--glucose-heatmap-1"],
  [54, "--glucose-heatmap-2"],
  [72, "--glucose-heatmap-3"],
  [100, "--glucose-heatmap-4"],
  [140, "--glucose-heatmap-5"],
  [180, "--glucose-heatmap-6"],
  [220, "--glucose-heatmap-7"],
  [260, "--glucose-heatmap-8"],
  [350, "--glucose-heatmap-9"],
];

/** The heatmap ramp as legend stops: each anchor and the colour drawn at it. */
export const GLUCOSE_HEATMAP_LEGEND_STOPS: ReadonlyArray<{ mgdl: number; color: string }> =
  GLUCOSE_HEATMAP_STOPS.map(([mgdl, cssVar]) => ({ mgdl, color: `var(${cssVar})` }));

/**
 * Days outside the focused band. Not a ramp anchor: it recedes in both schemes, where
 * `--glucose-heatmap-1` inverts to contrast with them, and drawing hyperglycaemia in the ramp's
 * hypo colour would contradict the reading shown on the same cell.
 */
export const GLUCOSE_HEATMAP_OUTSIDE_COLOR = "var(--glucose-heatmap-outside)";

/**
 * Blend the two heatmap stops bracketing `mgdl`, clamping outside the anchors.
 *
 * Mixes in sRGB rather than interpolating in JS so the stops can stay theme variables:
 * interpolation would have to read their computed values back out of the document and re-read them
 * on every theme change.
 */
export function getGlucoseHeatmapFill(mgdl: number, stops = GLUCOSE_HEATMAP_LEGEND_STOPS): string {
  return blendColorStops(mgdl, stops, "srgb");
}

/** A colour drawn at one glucose value. */
export interface GlucoseColorStop {
  mgdl: number;
  color: string;
}

/**
 * The colour at `mgdl` between stops ordered low to high, mixed in `space`; an end stop's colour
 * outside them.
 */
function blendColorStops(
  mgdl: number,
  stops: ReadonlyArray<GlucoseColorStop>,
  space: "srgb" | "oklch"
): string {
  const upper = stops.findIndex(({ mgdl: anchor }) => mgdl <= anchor);

  // Above every anchor (no match) or at/below the first one: clamp to an end stop.
  if (upper === -1) return stops[stops.length - 1].color;
  if (upper === 0) return stops[0].color;
  // An exact anchor is its own colour; blending would nest a 0%-weighted mix of it.
  if (stops[upper].mgdl === mgdl) return stops[upper].color;

  const { mgdl: loAnchor, color: loColor } = stops[upper - 1];
  const { mgdl: hiAnchor, color: hiColor } = stops[upper];
  const loShare = ((hiAnchor - mgdl) / (hiAnchor - loAnchor)) * 100;
  return `color-mix(in ${space}, ${loColor} ${loShare.toFixed(2)}%, ${hiColor})`;
}

/**
 * The stops a continuous gradient blends the range palette's colours between, or `undefined` where
 * the theme's own spectrum is drawn: only the distinct palette replaces it. Built once per
 * thresholds so a point costs only the bracket search.
 */
export function distinctRangeStops(
  palette: GlucoseRangePalette,
  thresholds: GlucoseThresholds | null
): GlucoseColorStop[] | undefined {
  return palette === "clarity" && thresholds ? glucoseRangeStops(thresholds) : undefined;
}

/** How a glucose line or its points are coloured: the mode, and the colour single mode draws in. */
export interface GlucoseColoring {
  mode: LineColorMode;
  color: string;
}

/**
 * `asked`, or one flat neutral while the thresholds are not known. The continuous spectrum and the
 * default single colour name ranges as much as the discrete buckets do, so every mode gives way.
 */
export function glucoseColoring(
  asked: GlucoseColoring,
  thresholds: GlucoseThresholds | null
): GlucoseColoring {
  return thresholds ? asked : { mode: LineColorMode.Single, color: GLUCOSE_NEUTRAL_COLOR };
}

/**
 * The range colours at their thresholds, low to high: in-range sits at the middle of the target
 * range. Thresholds out of order are sorted by value, so their colours swap places rather than the
 * blend running backwards.
 */
export function glucoseRangeStops(t: GlucoseThresholds): GlucoseColorStop[] {
  return [
    { mgdl: t.veryLow, color: "var(--glucose-very-low)" },
    { mgdl: t.low, color: "var(--glucose-low)" },
    { mgdl: (t.low + t.high) / 2, color: "var(--glucose-in-range)" },
    { mgdl: t.high, color: "var(--glucose-high)" },
    { mgdl: t.veryHigh, color: "var(--glucose-very-high)" },
  ].sort((a, b) => a.mgdl - b.mgdl);
}

/** The range colours blended in oklch between their thresholds. */
export function getGlucoseRangeBlend(mgdl: number, stops: ReadonlyArray<GlucoseColorStop>): string {
  return blendColorStops(mgdl, stops, "oklch");
}

/**
 * Resolve a glucose colour by mode. Threshold mode returns a `var(--glucose-*)` CSS variable
 * reference; continuous mode returns an `oklch(...)` string.
 */
export function getGlucoseColorByMode(
  mgdl: number,
  mode: Exclude<LineColorMode, typeof LineColorMode.Single>,
  thresholds: GlucoseThresholds
): string {
  return mode === LineColorMode.Continuous
    ? getGlucoseColorContinuous(mgdl)
    : getGlucoseColor(mgdl, thresholds);
}
