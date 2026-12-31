/**
 * Shared glucose presentation helpers — unit conversion/formatting, trend-direction glyphs and
 * rotations, the trend-chevron angle, and the delta colour scale. Pure and store-independent so
 * both the web app and the desktop companion render glucose identically. The web app re-exports
 * these from its own `utils/formatting` to keep a single source of truth.
 */

/** Display unit preference. */
export type GlucoseUnits = "mg/dl" | "mmol";

/** Whether a value the API sends as a plain string is one of the display units. */
export function isGlucoseUnits(value: unknown): value is GlucoseUnits {
  return value === "mg/dl" || value === "mmol";
}

/**
 * Milligrams per decilitre in one millimole per litre of glucose. Must equal
 * `GlucoseConstants.MgdlPerMmol`; `GlucoseMirrorTests` fails if it does not.
 */
export const MGDL_PER_MMOL = 18.0182;

/** Convert a glucose value from mg/dL to the given display units. */
export function convertToDisplayUnits(mgdl: number, units: GlucoseUnits): number {
  if (units === "mmol") {
    return Math.round((mgdl / MGDL_PER_MMOL) * 10) / 10;
  }
  return Math.round(mgdl);
}

/** Convert a glucose value from display units back to mg/dL. */
export function convertFromDisplayUnits(value: number, units: GlucoseUnits): number {
  if (units === "mmol") {
    return Math.round(value * MGDL_PER_MMOL);
  }
  return Math.round(value);
}

/**
 * Convert a glucose rate of change (per minute) from mg/dL to the given display units, to the
 * precision a rate is entered in: 0.1 mg/dL or 0.01 mmol/L.
 */
export function convertRateToDisplayUnits(mgdl: number, units: GlucoseUnits): number {
  if (units === "mmol") {
    return Math.round((mgdl / MGDL_PER_MMOL) * 100) / 100;
  }
  return Math.round(mgdl * 10) / 10;
}

/**
 * Convert a glucose rate of change (per minute) from display units back to mg/dL, keeping the
 * fraction: 0.01 mmol/L is 0.18 mg/dL, not 0.
 */
export function convertRateFromDisplayUnits(value: number, units: GlucoseUnits): number {
  if (units === "mmol") {
    return Math.round(value * MGDL_PER_MMOL * 100) / 100;
  }
  return Math.round(value * 10) / 10;
}

/** Format a glucose value for display (number; 1 dp for mmol, integer for mg/dL). */
export function formatGlucoseValue(mgdl: number, units: GlucoseUnits): number {
  const value = convertToDisplayUnits(mgdl, units);
  if (units === "mmol") {
    return Number(value.toFixed(1));
  }
  return Math.round(value);
}

/** Places a glucose value is written to: one in mmol/L, none in mg/dL. */
const glucoseDigits = (units: GlucoseUnits) => (units === "mmol" ? 1 : 0);

/**
 * A glucose value already in display units as text in the locale, with mmol/L always to one place
 * ("3.0", "10.0") so a threshold reads the same wherever it is written. {@link formatGlucoseValue}
 * gives a number, which drops a trailing zero.
 */
export function formatDisplayGlucoseText(
  value: number,
  units: GlucoseUnits,
  locale: string
): string {
  const digits = glucoseDigits(units);
  return value.toLocaleString(locale, {
    minimumFractionDigits: digits,
    maximumFractionDigits: digits,
  });
}

/** A glucose value in mg/dL as text in the locale, in the display units. */
export function formatGlucoseText(mgdl: number, units: GlucoseUnits, locale: string): string {
  return formatDisplayGlucoseText(formatGlucoseValue(mgdl, units), units, locale);
}

/**
 * The two edges of a glucose range as an en-dash range, with no unit: "3.9–10.0" or "70–180". A
 * single target, whose edges are equal, is one value: "110".
 */
export function formatGlucoseEdges(
  lowMgdl: number,
  highMgdl: number,
  units: GlucoseUnits,
  locale: string
): string {
  const low = formatGlucoseText(lowMgdl, units, locale);
  return lowMgdl === highMgdl ? low : `${low}–${formatGlucoseText(highMgdl, units, locale)}`;
}

/** A glucose range with its unit label: "3.9–10.0 mmol/L" or "70–180 mg/dL". */
export function formatGlucoseRangeText(
  lowMgdl: number,
  highMgdl: number,
  units: GlucoseUnits,
  locale: string
): string {
  return `${formatGlucoseEdges(lowMgdl, highMgdl, units, locale)} ${getUnitLabel(units)}`;
}

/**
 * A glucose delta as text in the locale, to the places a glucose value has. A sign shows on a rise
 * by default, and on a fall always; zero has none. Empty when there is no delta.
 */
export function formatGlucoseDelta(
  deltaMgdl: number | null | undefined,
  units: GlucoseUnits,
  locale: string,
  includeSign: boolean = true
): string {
  if (deltaMgdl == null) return "";
  const digits = glucoseDigits(units);
  return new Intl.NumberFormat(locale, {
    minimumFractionDigits: digits,
    maximumFractionDigits: digits,
    signDisplay: "exceptZero",
  })
    .formatToParts(convertToDisplayUnits(deltaMgdl, units))
    .filter((part) => includeSign || part.type !== "plusSign")
    .map((part) => part.value)
    .join("");
}

/**
 * How old a glucose reading may be and still be shown as current, for a client the server has not
 * answered yet. The server owns the number and serves it as the summary's `staleAfterMills`. Must
 * equal `GlucoseConstants.StaleAfterMinutes`; `GlucoseMirrorTests` fails if it does not.
 */
export const STALE_AFTER_MINUTES = 12;

/** The age past which a reading is stale: the served one, else {@link STALE_AFTER_MINUTES}. */
export function staleAfterMs(served?: number | null): number {
  return served != null && served > 0 ? served : STALE_AFTER_MINUTES * 60_000;
}

/**
 * Whether a reading is too old to show as current. A reading exactly at the limit is not, and one
 * with no time is.
 */
export function isReadingStale(
  mills: number | null | undefined,
  now: number,
  served?: number | null
): boolean {
  return mills == null || now - mills > staleAfterMs(served);
}

/** Human-readable unit label. */
export function getUnitLabel(units: GlucoseUnits): string {
  return units === "mmol" ? "mmol/L" : "mg/dL";
}

/**
 * Glyph shown when a direction cannot be drawn as an arrow. A CGM that reports no trend must never
 * read as a stable one, so the unknown case gets its own mark rather than the Flat arrow or blank
 * space a missing lookup would otherwise leave behind.
 */
export const UNKNOWN_DIRECTION_GLYPH = "?";

/**
 * Unicode glyph per drawable direction. `None`, `NotComputable` and `CgmError` are absent by design
 * — no arrow expresses them.
 */
const DIRECTION_GLYPHS: Record<string, string> = {
  TripleUp: "⤊",
  DoubleUp: "⇈",
  SingleUp: "↑",
  FortyFiveUp: "↗",
  Flat: "→",
  FortyFiveDown: "↘",
  SingleDown: "↓",
  DoubleDown: "⇊",
  TripleDown: "⤋",
  RateOutOfRange: "⇕",
};

/** Degrees to rotate an upward arrow icon by, per direction that an arrow can express. */
const DIRECTION_ROTATIONS: Record<string, number> = {
  TripleUp: 0,
  DoubleUp: 0,
  SingleUp: 0,
  FortyFiveUp: 45,
  Flat: 90,
  FortyFiveDown: 135,
  SingleDown: 180,
  DoubleDown: 180,
  TripleDown: 180,
};

/**
 * How many arrows a direction is drawn with, so the doubled and tripled directions stay
 * distinguishable from the single ones they share a rotation with. `0` when no arrow can express
 * the direction.
 */
const DIRECTION_ARROW_COUNTS: Record<string, number> = {
  TripleUp: 3,
  DoubleUp: 2,
  TripleDown: 3,
  DoubleDown: 2,
};

const CANONICAL_DIRECTIONS = new Map(
  [
    "None",
    "TripleUp",
    "DoubleUp",
    "SingleUp",
    "FortyFiveUp",
    "Flat",
    "FortyFiveDown",
    "SingleDown",
    "DoubleDown",
    "TripleDown",
    "NotComputable",
    "RateOutOfRange",
    "CgmError",
  ].map((name) => [name.toUpperCase(), name] as const)
);

/**
 * Canonical `GlucoseDirection` name for any casing/separator variant a caller may hold ("NONE",
 * "NOT COMPUTABLE", "FORTY_FIVE_UP"), or `""` when nothing recognisable arrived.
 */
export function canonicalDirection(direction: string | null | undefined): string {
  if (!direction) return "";
  return CANONICAL_DIRECTIONS.get(direction.toUpperCase().replace(/[^A-Z]/g, "")) ?? "";
}

/** Whether a direction names no trend at all, as when a CGM reports none or could not compute one. */
export function isTrendUnknown(direction: string | null | undefined): boolean {
  return ["", "None", "NotComputable"].includes(canonicalDirection(direction));
}

/**
 * What a CGM shows for a reading past the range its sensor can measure, or `null` for a
 * measurement. The web app writes the same words through its translations.
 */
export function pastRangeText(side: string | null | undefined): string | null {
  if (side === "Below") return "LOW";
  return side === "Above" ? "HIGH" : null;
}

/**
 * The direction to draw beside a reading, or `null` for none: a flat arrow beside LOW or HIGH would
 * say that glucose holds still, which a sensor cannot know past the range it measures.
 *
 * @param side The side of the sensor's range the reading was past; none for a measurement.
 */
export function shownDirection<T extends string | null | undefined>(
  direction: T,
  side: string | null | undefined
): T | null {
  return side && canonicalDirection(direction) === "Flat" ? null : direction;
}

/** Glyph for a direction, or {@link UNKNOWN_DIRECTION_GLYPH} when it has none. */
export function directionGlyph(direction: string | null | undefined): string {
  return DIRECTION_GLYPHS[canonicalDirection(direction)] ?? UNKNOWN_DIRECTION_GLYPH;
}

/**
 * Rotation for an upward arrow icon, or `null` when no arrow can express the direction. Callers
 * must then render {@link directionGlyph} unrotated — a rotated glyph would read as a trend the CGM
 * never reported.
 */
export function directionRotation(direction: string | null | undefined): number | null {
  return DIRECTION_ROTATIONS[canonicalDirection(direction)] ?? null;
}

/**
 * How many copies of the rotated arrow icon express the direction: one for the plain directions,
 * two for the doubled ones, three for the tripled ones, and `0` when {@link directionRotation}
 * refuses a rotation.
 */
export function directionArrowCount(direction: string | null | undefined): number {
  const name = canonicalDirection(direction);
  if (!(name in DIRECTION_ROTATIONS)) return 0;
  return DIRECTION_ARROW_COUNTS[name] ?? 1;
}

/**
 * Text-colour class for a trend direction, scaled by trend severity. Folds the spelling through
 * {@link canonicalDirection} first, so a caller holding a wire spelling ("NOT COMPUTABLE") or a
 * store value of unknown casing is classified rather than dropped to the muted default.
 *
 * Uses the theme's status tokens rather than fixed Tailwind palette colours, so the arrow matches
 * the chart in every theme instead of only the default one.
 */
export function deltaColorClass(direction: string | null | undefined): string {
  switch (canonicalDirection(direction)) {
    case "TripleUp":
    case "TripleDown":
    case "DoubleUp":
    case "DoubleDown":
      return "text-status-critical";
    case "SingleUp":
    case "SingleDown":
    case "FortyFiveUp":
    case "FortyFiveDown":
      return "text-status-warning";
    case "Flat":
      return "text-status-normal";
    default:
      return "text-muted-foreground";
  }
}

/**
 * The server's `GlucoseStatus` values. Mirrored here because the design system cannot import the
 * generated client; the web app's `glucose-status.ts` fails `check` if they drift.
 */
export type GlucoseStatusName =
  | "Unknown"
  | "Stale"
  | "UrgentLow"
  | "Low"
  | "InRange"
  | "High"
  | "UrgentHigh";

/** Fill of the current-reading tile. */
export type GlucoseTileVariant = "very-low" | "low" | "in-range" | "high" | "very-high" | "neutral";

export const glucoseStatusTileVariant: Record<GlucoseStatusName, GlucoseTileVariant> = {
  UrgentLow: "very-low",
  Low: "low",
  InRange: "in-range",
  High: "high",
  UrgentHigh: "very-high",
  Stale: "neutral",
  Unknown: "neutral",
};

/**
 * Tile fill for a server status. A status this build does not know (server deployed ahead of the
 * client) or none at all is neutral, never a colour derived from the value.
 */
export function glucoseTileVariant(status: string | null | undefined): GlucoseTileVariant {
  const known: Partial<Record<string, GlucoseTileVariant>> = glucoseStatusTileVariant;
  return (status && Object.hasOwn(known, status) && known[status]) || "neutral";
}

/** What a current-reading tile shows: its flat fill, and whether a host's artwork covers it. */
export interface GlucoseTileFill {
  fill: GlucoseTileVariant;
  painted: boolean;
}

/**
 * A stale reading shows the neutral fill and a disconnected one keeps its range fill; artwork is
 * painted only over the range fill of a current, connected reading.
 */
export function glucoseTileFill(
  variant: GlucoseTileVariant,
  { stale, disconnected }: { stale: boolean; disconnected: boolean }
): GlucoseTileFill {
  return {
    fill: stale ? "neutral" : variant,
    painted: !stale && !disconnected && variant !== "neutral",
  };
}
