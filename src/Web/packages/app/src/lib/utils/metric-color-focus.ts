import { GLUCOSE_HEATMAP_LEGEND_STOPS } from "@nocturne/charts/core";

export type ColorFocusRange = readonly [number, number];

/**
 * Pins the color `position` (0 to 1) of the way along a ramp to `value`. A `color` replaces the
 * ramp's own color there.
 */
export type ColorBoundary = {
  readonly value: number;
  readonly position: number;
  readonly color?: string;
};

/** Colors chosen for the ends of a ramp; an end left unset keeps the theme color. */
export type ColorEnds = { readonly low?: string; readonly high?: string };

export type RampStop = { readonly position: number; readonly color: string };

export const MAX_COLOR_BOUNDARIES = 16;
export const GLUCOSE_COLOR_MIN = GLUCOSE_HEATMAP_LEGEND_STOPS[0].mgdl;
export const GLUCOSE_COLOR_MAX = GLUCOSE_HEATMAP_LEGEND_STOPS.at(-1)!.mgdl;

/**
 * The heatmap ramp, positioned by its mg/dL anchors so an unwarped scale draws each anchor at its
 * own value.
 */
export const GLUCOSE_RAMP: readonly RampStop[] = GLUCOSE_HEATMAP_LEGEND_STOPS.map(
  ({ mgdl, color }) => ({
    position: (mgdl - GLUCOSE_COLOR_MIN) / (GLUCOSE_COLOR_MAX - GLUCOSE_COLOR_MIN),
    color,
  })
);

/** A single-hue intensity ramp, faint at the low end so an empty-looking day still reads as data. */
export function metricRamp(cssVar: string): readonly RampStop[] {
  return [
    { position: 0, color: `color-mix(in srgb, var(${cssVar}) 15%, transparent)` },
    { position: 1, color: `var(${cssVar})` },
  ];
}

export interface MetricScale {
  /** The theme ramp with the chosen colors in place. */
  ramp: readonly RampStop[];
  ends: ColorEnds;
  /**
   * The values the ramp spans; beyond it a value takes the end color. Set by the color range apart
   * from the window, so dimming and coloring move independently.
   */
  domain: ColorFocusRange;
  /** The extent of the slider and of the drawn scale. */
  axis: ColorFocusRange;
  /**
   * Values outside it are dimmed, except at an end that reaches the axis. An infinite upper end has
   * no limit, so a larger value that loads later is not dimmed.
   */
  window: ColorFocusRange;
  boundaries: readonly ColorBoundary[];
  /** How far a value outside the window is faded, 0 to 100. */
  dim: number;
}

export const GLUCOSE_LIMITS: ColorFocusRange = [GLUCOSE_COLOR_MIN, GLUCOSE_COLOR_MAX];

/**
 * A saved color range narrows the glucose ramp; without one the ramp keeps its fixed mg/dL domain,
 * so a color means the same reading whatever the window.
 */
export function glucoseScale(
  savedWindow: unknown,
  savedBoundaries: unknown,
  dim: number,
  savedEnds: ColorEnds = {},
  savedRange: unknown = null
): MetricScale {
  const boundaries = resolveColorBoundaries(savedBoundaries, GLUCOSE_LIMITS) ?? [];
  const ends = resolveColorEnds(savedEnds);
  const window = resolveColorFocusRange(savedWindow, GLUCOSE_LIMITS) ?? GLUCOSE_LIMITS;
  const domain = resolveColorFocusRange(savedRange, GLUCOSE_LIMITS) ?? GLUCOSE_LIMITS;
  return {
    ramp: paintRamp(GLUCOSE_RAMP, ends, boundaries, domain),
    ends,
    domain,
    axis: GLUCOSE_LIMITS,
    window,
    boundaries,
    dim,
  };
}

/**
 * A metric with no fixed meaning per value spans its ramp across a saved color range. Without one
 * it spans the window, so a window saved without a range keeps its colors; an end without a limit
 * is drawn at the largest value seen. The axis reaches past a saved window or range that is
 * smaller.
 */
export function intensityScale(
  cssVar: string,
  limits: ColorFocusRange,
  observedMax: number,
  savedWindow: unknown,
  savedBoundaries: unknown,
  dim: number,
  savedEnds: ColorEnds = {},
  savedRange: unknown = null
): MetricScale {
  const max = Number.isFinite(limits[1])
    ? limits[1]
    : Number.isFinite(observedMax) && observedMax > 0
      ? observedMax
      : 1;
  const automatic: ColorFocusRange = [limits[0], max];
  const window = resolveFocusWindow(savedWindow, limits) ?? limits;
  const domain =
    resolveColorFocusRange(savedRange, limits) ??
    resolveColorFocusRange([window[0], Number.isFinite(window[1]) ? window[1] : max]) ??
    automatic;
  // Checked against the limits, not the range: a boundary the range no longer reaches is
  // kept, and only the ramp ignores it.
  const boundaries = resolveColorBoundaries(savedBoundaries, limits) ?? [];
  const ends = resolveColorEnds(savedEnds);
  return {
    ramp: paintRamp(metricRamp(cssVar), ends, boundaries, domain),
    ends,
    domain,
    axis: [
      limits[0],
      Number.isFinite(limits[1])
        ? limits[1]
        : Math.max(max, finiteEnd(window), domain[1], boundaries.at(-1)?.value ?? 0),
    ],
    window,
    boundaries,
    dim,
  };
}

export function resolveColorFocusRange(
  candidate: unknown,
  limits: ColorFocusRange = [0, Infinity]
): ColorFocusRange | null {
  if (!Array.isArray(candidate) || candidate.length !== 2) return null;
  const [min, max] = candidate;
  return typeof min === "number" &&
    typeof max === "number" &&
    Number.isFinite(min) &&
    Number.isFinite(max) &&
    min >= limits[0] &&
    max > min &&
    max <= limits[1]
    ? [min, max]
    : null;
}

/** The largest value a window names: its upper end, or its lower one when it has no upper limit. */
function finiteEnd(window: ColorFocusRange): number {
  return Number.isFinite(window[1]) ? window[1] : window[0];
}

/**
 * A saved focus window. Saved as its low end alone it has no upper limit, which only a metric
 * without a fixed maximum allows; `savedFocusWindow` writes that form.
 */
export function resolveFocusWindow(
  candidate: unknown,
  limits: ColorFocusRange
): ColorFocusRange | null {
  if (!Array.isArray(candidate) || candidate.length !== 1)
    return resolveColorFocusRange(candidate, limits);
  const [min] = candidate;
  return limits[1] === Infinity && Number.isFinite(min) && min >= limits[0]
    ? [min, Infinity]
    : null;
}

export function savedFocusWindow(window: ColorFocusRange): number[] {
  return window[1] === Infinity ? [window[0]] : [...window];
}

/** The window as its handles stand on the axis: an end without a limit is at the far end. */
export function drawnWindow(scale: MetricScale): ColorFocusRange {
  return [scale.window[0], Math.min(scale.window[1], scale.axis[1])];
}

const HEX_COLOR = /^#[0-9a-f]{6}$/i;

/** The form a native color input reads and writes. */
export function isHexColor(candidate: unknown): candidate is string {
  return typeof candidate === "string" && HEX_COLOR.test(candidate);
}

/** Drops an end color that is not a hex color rather than refusing the pair. */
export function resolveColorEnds(candidate: ColorEnds): ColorEnds {
  const ends: { low?: string; high?: string } = {};
  if (isHexColor(candidate.low)) ends.low = candidate.low;
  if (isHexColor(candidate.high)) ends.high = candidate.high;
  return ends;
}

/**
 * The base ramp with the end colors in place of its ends. Once a boundary inside `domain` has a
 * color, the ramp runs only between the ends and the colored boundaries, so each color blends
 * straight into the next. A boundary the domain does not reach is ignored, as {@link rampPosition}
 * ignores it.
 */
export function paintRamp(
  base: readonly RampStop[],
  ends: ColorEnds,
  boundaries: readonly ColorBoundary[],
  domain: ColorFocusRange
): readonly RampStop[] {
  const pinned = boundaries.filter(
    (b): b is ColorBoundary & { color: string } =>
      b.color !== undefined && b.value > domain[0] && b.value < domain[1]
  );
  if (pinned.length > 0) {
    const first = base[0];
    const last = base[base.length - 1];
    return [
      { position: first.position, color: ends.low ?? first.color },
      ...pinned.map((b) => ({ position: b.position, color: b.color })),
      { position: last.position, color: ends.high ?? last.color },
    ];
  }
  if (!ends.low && !ends.high) return base;
  return base.map((stop, i, all) =>
    i === 0 && ends.low
      ? { ...stop, color: ends.low }
      : i === all.length - 1 && ends.high
        ? { ...stop, color: ends.high }
        : stop
  );
}

/**
 * Boundaries strictly inside `limits`, strictly increasing in both value and position, each with at
 * most a hex color.
 */
export function resolveColorBoundaries(
  candidate: unknown,
  limits: ColorFocusRange
): ColorBoundary[] | null {
  if (!Array.isArray(candidate) || candidate.length > MAX_COLOR_BOUNDARIES) return null;
  const boundaries: ColorBoundary[] = [];
  for (const item of candidate) {
    if (typeof item !== "object" || item === null || !("value" in item) || !("position" in item))
      return null;
    const { value, position } = item;
    const color = "color" in item ? item.color : undefined;
    if (
      (color !== undefined && color !== null && !isHexColor(color)) ||
      typeof value !== "number" ||
      typeof position !== "number" ||
      !Number.isFinite(value) ||
      !Number.isFinite(position) ||
      value <= limits[0] ||
      value >= limits[1] ||
      position <= 0 ||
      position >= 1
    )
      return null;
    const previous = boundaries.at(-1);
    if (previous && (value <= previous.value || position <= previous.position)) return null;
    boundaries.push(isHexColor(color) ? { value, position, color } : { value, position });
  }
  return boundaries;
}

function anchors(domain: ColorFocusRange, boundaries: readonly ColorBoundary[]) {
  return [
    { value: domain[0], position: 0 },
    ...boundaries.filter((b) => b.value > domain[0] && b.value < domain[1]),
    { value: domain[1], position: 1 },
  ];
}

/** Where `value` falls along the ramp, piecewise linear between the boundaries. */
export function rampPosition(
  value: number,
  domain: ColorFocusRange,
  boundaries: readonly ColorBoundary[] = []
): number {
  if (!(value > domain[0])) return 0;
  if (value >= domain[1]) return 1;
  const points = anchors(domain, boundaries);
  const upper = points.findIndex((point) => value <= point.value);
  const lo = points[upper - 1];
  const hi = points[upper];
  return lo.position + ((value - lo.value) / (hi.value - lo.value)) * (hi.position - lo.position);
}

/** The value drawn at `position` along the ramp; the inverse of {@link rampPosition}. */
export function rampValue(
  position: number,
  domain: ColorFocusRange,
  boundaries: readonly ColorBoundary[] = []
): number {
  if (position <= 0) return domain[0];
  if (position >= 1) return domain[1];
  const points = anchors(domain, boundaries);
  const upper = points.findIndex((point) => position <= point.position);
  const lo = points[upper - 1];
  const hi = points[upper];
  return (
    lo.value + ((position - lo.position) / (hi.position - lo.position)) * (hi.value - lo.value)
  );
}

/**
 * Blend the two ramp stops bracketing `position`. Mixes in CSS rather than in JS so stops can stay
 * theme variables, as `getGlucoseHeatmapFill` does.
 */
export function rampColor(ramp: readonly RampStop[], position: number): string {
  const upper = ramp.findIndex((stop) => position <= stop.position);
  if (upper === -1) return ramp[ramp.length - 1].color;
  if (upper === 0 || ramp[upper].position === position) return ramp[upper].color;
  const lo = ramp[upper - 1];
  const hi = ramp[upper];
  const loShare = ((hi.position - position) / (hi.position - lo.position)) * 100;
  return `color-mix(in srgb, ${lo.color} ${loShare.toFixed(2)}%, ${hi.color})`;
}

export function scaleColor(value: number, scale: MetricScale): string {
  return rampColor(scale.ramp, rampPosition(value, scale.domain, scale.boundaries));
}

export function isOutsideWindow(value: number, scale: MetricScale): boolean {
  const [low, high] = scale.window;
  return (low > scale.axis[0] && value < low) || (high < scale.axis[1] && value > high);
}

/** A day's fill: its ramp color, faded when it falls outside the focus window. */
export function scaleFill(value: number, scale: MetricScale): string {
  const color = scaleColor(value, scale);
  if (!isOutsideWindow(value, scale)) return color;
  return `color-mix(in srgb, ${color} ${Math.round(100 - scale.dim)}%, transparent)`;
}

/**
 * The scale across its axis as a CSS gradient. Color is piecewise linear in value between the axis
 * ends, the domain ends, the boundaries and the values the ramp stops land on, so stopping the
 * gradient at exactly those points draws it without sampling.
 */
export function scaleGradient(scale: MetricScale): string {
  const { axis, domain, boundaries, ramp } = scale;
  const span = axis[1] - axis[0] || 1;
  const breaks = [
    ...new Set([
      axis[0],
      axis[1],
      domain[0],
      domain[1],
      ...boundaries.map((b) => b.value),
      ...ramp.map((stop) => rampValue(stop.position, domain, boundaries)),
    ]),
  ]
    .filter((value) => value >= axis[0] && value <= axis[1])
    .sort((a, b) => a - b);
  const stops = breaks.map(
    (value) => `${scaleColor(value, scale)} ${(((value - axis[0]) / span) * 100).toFixed(3)}%`
  );
  return `linear-gradient(to right in srgb, ${stops.join(", ")})`;
}

/**
 * Pins the color currently drawn at the middle of the widest gap between the ends of the range the
 * window and domain share, or of the whole domain when the window lies outside it, and the
 * boundaries inside it, so adding a boundary leaves the scale unchanged until it moves.
 */
export function addColorBoundary(
  scale: MetricScale,
  snap: (value: number) => number = (value) => value
): ColorBoundary[] | null {
  const { boundaries, domain } = scale;
  if (boundaries.length >= MAX_COLOR_BOUNDARIES) return null;
  const overlaps = scale.window[0] < domain[1] && scale.window[1] > domain[0];
  const low = overlaps ? Math.max(scale.window[0], domain[0]) : domain[0];
  const high = overlaps ? Math.min(scale.window[1], domain[1]) : domain[1];
  if (!(low < high)) return null;
  const edges = [low, ...boundaries.map((b) => b.value).filter((v) => v > low && v < high), high];
  let gap = 0;
  for (let i = 1; i < edges.length; i++) {
    if (edges[i] - edges[i - 1] > edges[gap + 1] - edges[gap]) gap = i - 1;
  }
  const value = snap((edges[gap] + edges[gap + 1]) / 2);
  if (!(value > low && value < high)) return null;
  const position = rampPosition(value, domain, boundaries);
  if (boundaries.some((b) => b.value === value)) return null;
  const candidate = fitOutsideDomain(
    [...boundaries, { value, position }].sort((a, b) => a.value - b.value),
    domain
  );
  // Checked against the axis, not the domain: boundaries the domain no longer reaches are kept.
  return resolveColorBoundaries(candidate, [scale.axis[0], Infinity]);
}

/**
 * Boundaries outside `domain` keep the positions they had in an earlier, wider domain, and the ramp
 * ignores them. Where those positions no longer increase into the boundaries inside it, they are
 * spread evenly beside them instead, keeping their order and their colors.
 */
function fitOutsideDomain(
  boundaries: readonly ColorBoundary[],
  domain: ColorFocusRange
): ColorBoundary[] {
  const below = boundaries.filter((b) => b.value <= domain[0]);
  const inside = boundaries.filter((b) => b.value > domain[0] && b.value < domain[1]);
  const above = boundaries.filter((b) => b.value >= domain[1]);
  const floor = inside[0]?.position ?? 1;
  const ceiling = inside.at(-1)?.position ?? 0;
  const spread = (group: readonly ColorBoundary[], from: number, to: number) =>
    group.map((b, i) => ({ ...b, position: from + ((i + 1) / (group.length + 1)) * (to - from) }));
  const increasing = (group: readonly ColorBoundary[]) =>
    group.every((b, i) => i === 0 || b.position > group[i - 1].position);
  return [
    ...(increasing(below) && (below.at(-1)?.position ?? 0) < floor
      ? below
      : spread(below, 0, floor)),
    ...inside,
    ...(increasing(above) && (above[0]?.position ?? 1) > ceiling
      ? above
      : spread(above, ceiling, 1)),
  ];
}

export function insertSliderSteps(base: readonly number[], extra: readonly number[]): number[] {
  const result = [...base];
  for (const value of extra) {
    let low = 0,
      high = result.length;
    while (low < high) {
      const middle = (low + high) >>> 1;
      if (result[middle] < value) low = middle + 1;
      else high = middle;
    }
    if (result[low] !== value) result.splice(low, 0, value);
  }
  return result;
}
