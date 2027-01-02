import {
  ChartSpanState,
  DeviceEventType,
  MealPeriod,
  StateSpanCategory,
  SystemEventType,
} from "./enums.js";

/**
 * Every word the chart draws. The package translates nothing: the host builds this in the viewer's
 * language and passes it in. A function takes values already formatted for display.
 */
export interface ChartLabels {
  glucose: string;
  /** The name of a forecast glucose value. */
  forecast: string;
  /** The name of a value of a forecast that starts from a reading past the sensor's range. */
  forecastEstimate: string;
  bolus: string;
  carbs: string;
  iob: string;
  cob: string;
  /** The IOB and COB track's name. */
  iobCob: string;
  basal: string;
  autoBasal: string;
  tempBasal: string;
  extendedBolus: string;
  /** Said under an insulin on board that holds an extended bolus of which the details are not known. */
  extendedBolusCountedWhole: string;
  /** Said of an extended bolus in the basal area: which bolus marker is the same insulin. */
  basalCountedByBolus: (units: string, time: string) => string;
  /** Said of a bolus whose extended part the basal area shows too. */
  extendedPartInBasal: string;
  scheduled: string;
  scheduledBasal: string;
  suspended: string;
  percent: string;
  pumpMode: string;
  /** The pump mode lane's name. */
  mode: string;
  override: string;
  overrides: string;
  temporaryTarget: string;
  profile: string;
  activity: string;
  sleep: string;
  lastPumpSync: string;
  notReportedByPump: string;
  /** Basal time with no known rate. */
  noBasalSchedule: string;
  fingerstickBg: string;
  /** A fluid intake record's name. */
  fluid: string;
  note: string;
  /** A note whose writer is known, e.g. "Note from Anna". */
  noteFrom: (author: string) => string;
  /** A reading the sensor marked invalid, which no statistic counts. */
  sensorError: string;
  /** What the sensor read, before smoothing. */
  unsmoothed: string;
  /** The value of a reading lower than the sensor can measure, in place of its number. */
  belowSensorRange: string;
  /** The value of a reading higher than the sensor can measure, in place of its number. */
  aboveSensorRange: string;
  /** A period statistics leave out, which the chart shades. */
  excludedFromStatistics: string;
  inRange: string;
  veryHigh: string;
  high: string;
  low: string;
  veryLow: string;
  sensor: string;
  site: string;
  reservoir: string;
  battery: string;
  loadingPredictions: string;
  predictionsUnavailable: string;
  /** The basal track's axis unit. */
  unitsPerHour: string;
  /** The IOB track's axis unit. */
  insulinUnits: string;
  /** An insulin amount, e.g. "1.5U". */
  insulinAmount: (units: string) => string;
  /** A carb amount, e.g. "30g". */
  carbAmount: (grams: string) => string;
  /** A fluid volume, e.g. "250 mL". */
  fluidAmount: (milliliters: string) => string;
  /** A basal rate, e.g. "0.80U/h". */
  basalRate: (rate: string) => string;
  /** A long-acting injection: its amount and, when known, the insulin's name. */
  basalInjection: (units: string, insulinName: string | undefined) => string;
  rangeLimits: (low: string, high: string) => string;
  target: (range: string) => string;
  alarms: (count: number) => string;
  scheduledTrackers: (count: number) => string;
  mealPeriod: (period: MealPeriod) => string;
  deviceEvent: (type: DeviceEventType) => string;
  systemEvent: (type: SystemEventType) => string;
  /** An activity span's name, e.g. "Exercise". */
  spanCategory: (category: StateSpanCategory) => string;
  /**
   * A `ChartSpanState` in the viewer's language; any other state is its source's words, as they
   * are.
   */
  spanState: (state: string) => string;
  /** A state that is not known to be current, with how long ago it was, e.g. "Automatic, 3h ago". */
  spanStateAge: (state: string, age: string) => string;
}

/** The labels that name one member of an enum, and the members each can be asked for. */
const ENUM_LABELS = {
  mealPeriod: MealPeriod,
  deviceEvent: DeviceEventType,
  systemEvent: SystemEventType,
  spanCategory: StateSpanCategory,
  spanState: ChartSpanState,
} as const;
type EnumLabel = keyof typeof ENUM_LABELS;

const FIRST = "\u0001";
const SECOND = "\u0002";

/**
 * A ChartLabels as plain data, so it can cross to a worker thread: its words as they are, and each
 * function called with stand-ins for its values. A count is kept for one and for many only, which
 * is all a language with two plural forms needs; the static charts draw no counted words.
 */
export interface SerializedChartLabels {
  words: Omit<ChartLabels, ChartLabelFunction>;
  templates: Record<Exclude<ChartLabelFunction, CountedLabel | EnumLabel>, string>;
  counted: Record<CountedLabel, { one: string; many: string }>;
  enums: Record<EnumLabel, Record<string, string>>;
}

type ChartLabelFunction =
  | "insulinAmount"
  | "carbAmount"
  | "fluidAmount"
  | "basalRate"
  | "basalCountedByBolus"
  | "noteFrom"
  | "basalInjection"
  | "rangeLimits"
  | "target"
  | "alarms"
  | "scheduledTrackers"
  | "spanStateAge"
  | EnumLabel;

type CountedLabel = "alarms" | "scheduledTrackers";

const MANY = 7;

function memberLabels<E extends string>(
  members: Readonly<Record<string, E>>,
  label: (member: E) => string
): Record<string, string> {
  return Object.fromEntries(Object.values(members).map((member) => [member, label(member)]));
}

export function serializeChartLabels(labels: ChartLabels): SerializedChartLabels {
  const {
    insulinAmount,
    carbAmount,
    fluidAmount,
    basalRate,
    basalCountedByBolus,
    noteFrom,
    basalInjection,
    rangeLimits,
    target,
    alarms,
    scheduledTrackers,
    mealPeriod,
    deviceEvent,
    systemEvent,
    spanCategory,
    spanState,
    spanStateAge,
    ...words
  } = labels;
  return {
    words,
    templates: {
      insulinAmount: insulinAmount(FIRST),
      carbAmount: carbAmount(FIRST),
      fluidAmount: fluidAmount(FIRST),
      basalRate: basalRate(FIRST),
      basalCountedByBolus: basalCountedByBolus(FIRST, SECOND),
      noteFrom: noteFrom(FIRST),
      basalInjection: basalInjection(FIRST, SECOND),
      rangeLimits: rangeLimits(FIRST, SECOND),
      target: target(FIRST),
      spanStateAge: spanStateAge(FIRST, SECOND),
    },
    counted: {
      alarms: { one: alarms(1), many: alarms(MANY) },
      scheduledTrackers: { one: scheduledTrackers(1), many: scheduledTrackers(MANY) },
    },
    enums: {
      mealPeriod: memberLabels(ENUM_LABELS.mealPeriod, mealPeriod),
      deviceEvent: memberLabels(ENUM_LABELS.deviceEvent, deviceEvent),
      systemEvent: memberLabels(ENUM_LABELS.systemEvent, systemEvent),
      spanCategory: memberLabels(ENUM_LABELS.spanCategory, spanCategory),
      spanState: memberLabels(ENUM_LABELS.spanState, spanState),
    },
  };
}

export function deserializeChartLabels(data: SerializedChartLabels): ChartLabels {
  const fill = (template: string, first: string, second = "") =>
    template.replaceAll(FIRST, first).replaceAll(SECOND, second);
  const count =
    ({ one, many }: { one: string; many: string }) =>
    (n: number) =>
      n === 1 ? one : many.replaceAll(String(MANY), String(n));
  const member = (label: EnumLabel) => (value: string) => data.enums[label][value] ?? value;
  return {
    ...data.words,
    insulinAmount: (units) => fill(data.templates.insulinAmount, units),
    carbAmount: (grams) => fill(data.templates.carbAmount, grams),
    fluidAmount: (milliliters) => fill(data.templates.fluidAmount, milliliters),
    basalRate: (rate) => fill(data.templates.basalRate, rate),
    basalCountedByBolus: (units, time) => fill(data.templates.basalCountedByBolus, units, time),
    noteFrom: (author) => fill(data.templates.noteFrom, author),
    basalInjection: (units, name) => fill(data.templates.basalInjection, units, name ?? ""),
    rangeLimits: (low, high) => fill(data.templates.rangeLimits, low, high),
    target: (range) => fill(data.templates.target, range),
    alarms: count(data.counted.alarms),
    scheduledTrackers: count(data.counted.scheduledTrackers),
    mealPeriod: member("mealPeriod"),
    deviceEvent: member("deviceEvent"),
    systemEvent: member("systemEvent"),
    spanCategory: member("spanCategory"),
    spanState: member("spanState"),
    spanStateAge: (state, age) => fill(data.templates.spanStateAge, state, age),
  };
}
