import { SensorRangeSide } from "@nocturne/api-client";
import {
  getUnitLabel,
  isTrendUnknown,
  type GlucoseTileVariant,
  type GlucoseUnits,
} from "@nocturne/ui/glucose";
import type { DisplayedGlucose } from "#lib/stores/current-glucose-status.svelte.js";
import type { UploaderBattery } from "#lib/components/dashboard/uploader-battery.js";
import { getDirectionInfo } from "./direction-info.svelte.js";
import {
  formatGlucoseDelta,
  formatList,
  formatMediumDateTime,
  relativeAge,
  time,
} from "./formatting.js";
import { rangeWord, spokenValue } from "./glucose-reading-text.svelte.js";
import { getGlucoseTileVariant } from "./glucose-status.js";
import { plural } from "./plural.js";
import { shownGlucose, shownTrend } from "./shown-glucose.svelte.js";

/** What the colour of the field says: a range, or why there is none. */
export type GlucoseFieldTone = Exclude<GlucoseTileVariant, "neutral"> | "old" | "none" | "unset";

export interface GlucoseFieldText {
  tone: GlucoseFieldTone;
  loading: boolean;
  /** The number, LOW or HIGH, or a dash. */
  value: string;
  unit: string | null;
  direction: string | null;
  word: string;
  detail: string;
  /** Stands in for `detail` where the field is too narrow for it. */
  shortDetail: string | null;
  age: string;
  /** Stands in for `age` in the bar, where a time beside the age has no room. */
  barAge: string | null;
  disconnected: boolean;
  battery: UploaderBattery | null;
  /** All of the above as one accessible name. */
  name: string;
}

export interface GlucoseFieldState {
  glucose: Omit<DisplayedGlucose, "currentBG">;
  units: GlucoseUnits;
  /** The page has not read a reading itself yet. */
  loading: boolean;
  /** Whether the reading in `glucose` is old: {@link isShownReadingStale}. */
  stale: boolean;
  disconnected: boolean;
  /** By the server's clock. */
  now: number;
  battery: UploaderBattery | null;
}

const DAY_MINUTES = 24 * 60;

const ageMinutes = (mills: number, now: number) => Math.max(0, Math.floor((now - mills) / 60_000));

/** The age of a reading, to the minute for its first day. */
export function readingAge(mills: number, now: number): string {
  const minutes = ageMinutes(mills, now);
  if (minutes < 1 || minutes >= DAY_MINUTES) return relativeAge(mills, { now });
  if (minutes < 60) return plural(minutes, ["# min ago", "# min ago"]);
  const hours = Math.floor(minutes / 60);
  const rest = minutes % 60;
  // @wc-include
  return rest === 0 ? `${hours} h ago` : `${hours} h ${rest} min ago`;
}

/** When an old reading was taken: a time alone names no day, so past a day it is the date. */
function oldReadingAge(mills: number, now: number): string {
  if (ageMinutes(mills, now) >= DAY_MINUTES) return formatMediumDateTime(mills);
  // @wc-include
  return `${readingAge(mills, now)}, at ${time(mills)}`;
}

function trendWords(direction: string | null): string | null {
  if (direction === null) return null;
  // @wc-include
  if (isTrendUnknown(direction)) return "trend unknown";
  return getDirectionInfo(direction).label;
}

function sideWords(side: SensorRangeSide): string {
  // @wc-include
  if (side === SensorRangeSide.Below) return "Below the sensor range";
  // @wc-include
  return "Above the sensor range";
}

type Shown = Omit<GlucoseFieldText, "disconnected" | "battery" | "name" | "loading">;

const nothing = (word: string, detail = ""): Shown => ({
  tone: "none",
  value: "–",
  unit: null,
  direction: null,
  word,
  detail,
  shortDetail: null,
  age: "",
  barAge: null,
});

function withoutValue({ glucose, loading }: GlucoseFieldState): Shown {
  // @wc-include
  if (loading) return nothing("Loading");
  // @wc-include
  if (glucose.readRefused) return nothing("Glucose is not shared");
  // @wc-include
  if (glucose.readFailed) return nothing("Glucose could not be loaded");
  // A newest reading that has no value says nothing of the ones before it.
  // @wc-include
  return nothing("No reading", glucose.mills ? "" : "Nothing in the last 24 hours");
}

/**
 * What the field of the current glucose shows and speaks. The range is the server's status: a
 * reading it has not classified is on the neutral field, with no range word.
 */
export function glucoseFieldText(state: GlucoseFieldState): GlucoseFieldText {
  const { glucose, units, now, disconnected } = state;
  const { value, outsideSensorRange: side, mills } = glucose;
  const old = state.stale;
  // Beside no reading the battery would be the only figure on the field, and read as one.
  const battery = value === null ? null : state.battery;
  const spoken: string[] = [];
  let shown: Shown;

  if (value === null) {
    shown = withoutValue(state);
    spoken.push(shown.word, shown.detail);
  } else {
    const variant = getGlucoseTileVariant(glucose.status);
    const trend = shownTrend(glucose, old);
    const direction = trend?.direction ?? null;
    const words = trendWords(direction);
    const past = side ? sideWords(side) : null;
    // The number of a reading past the sensor's range is a stand-in, and so is a change from it.
    const change = side ? "" : formatGlucoseDelta(trend?.change, units);
    const trendText = formatList(
      [words, change].filter((it): it is string => !!it),
      "unit"
    );
    shown = {
      tone: old ? "old" : variant === "neutral" ? "unset" : variant,
      value: shownGlucose(value, side, units),
      unit: side ? null : getUnitLabel(units),
      direction,
      // @wc-include
      word: old ? "Old reading" : (rangeWord(glucose.status) ?? "Range not known"),
      detail: old ? "" : (past ?? trendText),
      // @wc-include
      shortDetail: side && !old ? "Sensor limit" : null,
      age: mills ? (old ? oldReadingAge(mills, now) : readingAge(mills, now)) : "",
      barAge: old && mills && ageMinutes(mills, now) < DAY_MINUTES ? readingAge(mills, now) : null,
    };
    spoken.push(spokenValue(value, side, units), shown.word, trendText, shown.age);
  }

  // @wc-include
  if (disconnected) spoken.push("No connection");
  // @wc-include
  if (battery) spoken.push(`Uploader battery ${battery.text}`);
  const said = formatList(spoken.filter(Boolean), "unit");
  return {
    ...shown,
    loading: state.loading && value === null,
    disconnected,
    battery,
    // @wc-include
    name: `Current glucose: ${said}`,
  };
}
