// A .svelte.ts module so wuchale extracts its strings.
import { wholePercent } from "#lib/utils/formatting.js";
import { getContext, setContext } from "svelte";
import {
  type ChartOptionsDto,
  type ClockChartConfig,
  type ClockElement,
  type ClockFaceConfig,
  type ClockFaceData,
  type ClockPartAccessDto,
  type ClockTrackerDto,
} from "@nocturne/api-client";
import { ClockChartConfigSchema } from "@nocturne/api-client/schemas";
import { hasShown } from "#lib/components/trackers/schedule.js";
import { scopeLabels } from "#lib/constants/scope-labels.svelte.js";
import type { PredictionData, TransformedChartData } from "@nocturne/charts/core";

/**
 * What a clock face shows beyond the latest reading, as the API read it for the face: the public
 * clock polls it by the face's id, the editor previews it for the layout being edited. Null until
 * the first read, so an element shows nothing rather than a stand-in value.
 */
export interface ClockFaceDataSource {
  readonly data: ClockFaceData | null;
  readonly chart: TransformedChartData | null;
  readonly predictions: PredictionData | null;
  /** Why the latest chart read failed; null once a read has succeeded. */
  readonly chartError: string | null;
}

const CLOCK_FACE_DATA_KEY = "nocturne:app:clock-face-data";

// Stryker disable next-line ObjectLiteral: reading it needs a component; ClockChart.svelte.test.ts "is none, and no forecast is drawn, when the face holds no data source" fails on it
const NO_DATA: ClockFaceDataSource = {
  data: null,
  chart: null,
  predictions: null,
  chartError: null,
};

export function setClockFaceDataSource(source: ClockFaceDataSource): void {
  setContext(CLOCK_FACE_DATA_KEY, source);
}

/** The provided source, or one with nothing in it. */
export function getClockFaceDataSource(): ClockFaceDataSource {
  return getContext<ClockFaceDataSource>(CLOCK_FACE_DATA_KEY) ?? NO_DATA;
}

/**
 * What a clock element draws when its config names none, as the API serves it from
 * `getChartOptions`. Every field of the chart config is present, so an element never falls back to
 * a value of its own.
 */
export interface ClockDefaults {
  hours: number;
  minutesAhead: number;
  chart: Required<ClockChartConfig>;
}

/** The defaults the API served, or null until it has served all of them. */
export function clockDefaultsOf(options: ChartOptionsDto | undefined): ClockDefaults | null {
  const chart = ClockChartConfigSchema.required().safeParse(options?.chartDefaults);
  if (!chart.success || options?.defaultHours === undefined) return null;
  if (options.defaultMinutesAhead === undefined) return null;
  return {
    hours: options.defaultHours,
    minutesAhead: options.defaultMinutesAhead,
    chart: chart.data,
  };
}

/** A summary element's time in range, as the face shows it. */
export function inRangeLabel(percent: number): string {
  return `${wholePercent(percent)} in range`;
}

/**
 * The trackers a tracker element shows: the one it names, or every one in its categories (all of
 * them when it names none), once the time the server resolved for the element's threshold has
 * passed.
 */
export function visibleTrackers(
  element: ClockElement,
  data: ClockFaceData | null,
  now: number
): ClockTrackerDto[] {
  const categories = element.categories ?? [];
  return (data?.trackers ?? []).filter((tracker) => {
    if (element.type === "tracker" && tracker.definitionId !== element.definitionId) return false;
    if (
      element.type === "trackers" &&
      categories.length > 0 &&
      !categories.includes(tracker.category ?? "")
    )
      return false;
    return hasShown(tracker.shownFrom?.[element.visibilityThreshold ?? ""], now);
  });
}

/** Element types whose values the face data endpoints read. */
const DATA_ELEMENT_TYPES: ReadonlySet<string> = new Set([
  "iob",
  "cob",
  "basal",
  "forecast",
  "summary",
  "tracker",
  "trackers",
]);

function elementsOf(config: ClockFaceConfig | undefined): ClockElement[] {
  return (config?.rows ?? []).flatMap((row) => row.elements ?? []);
}

/** Whether the face has an element the data endpoint serves. */
export function faceReadsData(config: ClockFaceConfig | undefined): boolean {
  return elementsOf(config).some((e) => DATA_ELEMENT_TYPES.has(e.type ?? ""));
}

/** Whether the face has a chart element. */
export function faceDrawsChart(config: ClockFaceConfig | undefined): boolean {
  return elementsOf(config).some((e) => e.type === "chart");
}

/**
 * Only what decides the values a layout reads, so the editor's preview query keeps its key while
 * the face is restyled or moved around.
 */
export function dataShapeOf(config: ClockFaceConfig): ClockFaceConfig {
  return {
    rows: [
      {
        elements: elementsOf(config)
          .filter((e) => DATA_ELEMENT_TYPES.has(e.type ?? ""))
          .map((e) => ({
            type: e.type,
            hours: e.hours ?? undefined,
            minutesAhead: e.minutesAhead ?? undefined,
            definitionId: e.definitionId || undefined,
            visibilityThreshold: e.visibilityThreshold || undefined,
          })),
      },
    ],
  };
}

/** A chart's on or off flag, or undefined when the chart does not set it. */
export function chartFlag(
  config: ClockChartConfig | null | undefined,
  key: string
): boolean | undefined {
  const flag: unknown = config
    ? Object.entries(config).find(([name]) => name === key)?.[1]
    : undefined;
  return typeof flag === "boolean" ? flag : undefined;
}

/**
 * The chart flags the server's chart read branches on, as it lists them with the parts a caller may
 * add; the drawing settings and layout flags are not among them.
 */
function chartReadFlags(parts: readonly ClockPartAccessDto[]): string[] {
  return parts.flatMap((p) => (p.type === "chart" && p.feature ? [p.feature] : []));
}

/** The forecast settings that decide which curves the chart read serves, and how far. */
const FORECAST_SETTINGS = ["predictionMinutes", "predictionDisplayMode"] as const;

/** Only what decides the chart read a layout makes, as {@link dataShapeOf} is for its values. */
export function chartShapeOf(
  config: ClockFaceConfig,
  parts: readonly ClockPartAccessDto[]
): ClockFaceConfig {
  const flags = chartReadFlags(parts);
  return {
    rows: [
      {
        elements: elementsOf(config)
          .filter((e) => e.type === "chart")
          .map((e) => ({
            type: e.type,
            hours: e.hours ?? undefined,
            chartConfig: Object.fromEntries([
              ...flags
                .filter((flag) => chartFlag(e.chartConfig, flag) !== undefined)
                .map((flag) => [flag, chartFlag(e.chartConfig, flag)]),
              ...FORECAST_SETTINGS.filter((setting) => e.chartConfig?.[setting] !== undefined).map(
                (setting) => [setting, e.chartConfig?.[setting]]
              ),
            ]),
          })),
      },
    ],
  };
}

/**
 * Whether the caller may add the part: false until the API has said what the caller may add, so
 * nothing is added that the save would refuse.
 */
export function canAdd(
  parts: readonly ClockPartAccessDto[] | undefined,
  type: string,
  feature?: string
): boolean {
  return parts !== undefined && missingScopeFor(parts, type, feature) === null;
}

/**
 * The scope the caller lacks to add a part, as the API reports it; null when the caller may add it
 * or the API has not answered yet. A chart's base is `feature` undefined.
 */
export function missingScopeFor(
  parts: readonly ClockPartAccessDto[],
  type: string,
  feature?: string
): string | null {
  return (
    parts.find((p) => p.type === type && (p.feature ?? undefined) === feature)?.missingScope ?? null
  );
}

/** The longest snooze one press on a clock makes, as the API reports it; null until it answers. */
export function clockSnoozeMinutes(
  parts: readonly ClockPartAccessDto[] | undefined
): number | null {
  return (
    parts?.find((p) => p.type === "settings" && p.feature === "allowSnooze")?.snoozeMinutes ?? null
  );
}

/** Why the caller cannot add a part, for the editor to show beside it. */
export function missingScopeReason(scope: string): string {
  const labels: Record<string, string | undefined> = scopeLabels();
  const label = labels[scope] ?? scope;
  return `You need the "${label}" permission.`;
}
