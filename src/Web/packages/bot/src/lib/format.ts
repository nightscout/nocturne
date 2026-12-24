import {
  MGDL_PER_MMOL,
  UNKNOWN_DIRECTION_GLYPH,
  canonicalDirection,
  pastRangeText,
  shownDirection,
} from "@nocturne/ui/glucose";
import { relativeAge } from "@nocturne/ui/relative-time";

// Plain-text arrows rather than the web app's Unicode glyphs: chat platforms render these
// legibly everywhere. Directions with no arrow fall through to UNKNOWN_DIRECTION_GLYPH.
export const TREND_ARROWS: Record<string, string> = {
  TripleUp: "^^^",
  DoubleUp: "^^",
  SingleUp: "^",
  FortyFiveUp: "/",
  Flat: "->",
  FortyFiveDown: "\\",
  SingleDown: "v",
  DoubleDown: "vv",
  TripleDown: "vvv",
};

export function formatGlucose(mgdl: number, unit: "mg/dL" | "mmol/L"): string {
  if (unit === "mmol/L") return `${(mgdl / MGDL_PER_MMOL).toFixed(1)} mmol/L`;
  return `${mgdl} mg/dL`;
}

/**
 * The value and trend arrow of a reading; LOW or HIGH, with no unit, for one past the sensor's
 * range.
 */
export function readingText(
  reading: { mgdl: number; direction?: string | null; outsideSensorRange?: string | null },
  unit: "mg/dL" | "mmol/L"
): string {
  const value = pastRangeText(reading.outsideSensorRange) ?? formatGlucose(reading.mgdl, unit);
  const direction = shownDirection(reading.direction, reading.outsideSensorRange);
  return direction ? `${value} ${trendArrow(direction)}` : value;
}

export function trendArrow(direction: string): string {
  return TREND_ARROWS[canonicalDirection(direction)] ?? UNKNOWN_DIRECTION_GLYPH;
}

export function timeAgo(
  dateMs: number,
  locale: string = new Intl.DateTimeFormat().resolvedOptions().locale
): string {
  return relativeAge(dateMs, locale);
}
