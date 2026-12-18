import type { CustomReportCatalogue } from "@nocturne/api-client";
import { bgLabel, displayGlucoseText, formatList, listSeparators } from "#lib/utils/formatting.js";
import { daysText, hoursText, minutesText } from "#lib/utils/count-phrases.svelte.js";
import type { StarterGroup } from "./starters.js";
import {
  convertFromDisplayUnits,
  convertToDisplayUnits,
  type GlucoseUnits,
} from "@nocturne/ui/glucose";
import {
  CURVE,
  Vocabulary,
  bindingsOf,
  type Along,
  type AnchorId,
  type Cell,
  type CombineOp,
  type DayGroupPresetId,
  type DayKind,
  type EventShow,
  type Family,
  type LeaveOutId,
  type LensId,
  type MarkChoice,
  type Outcome,
  type RangePresetId,
  type SignalId,
  type Weekday,
  type WhenAxis,
} from "./catalogue-vocabulary.js";
import {
  accessReason,
  alongPhrase,
  anchorHeading,
  anchorPhrase,
  dayGroupPresetLabel,
  wholeDaysText,
  leaveOutPhrase,
  lensLabel,
  markLabel,
  outcomeLabel,
  outcomePhrase,
  rangeLabel,
  signalLabel,
  signalPhrase,
  weekdayName,
  whenAxisLabel,
  whenPhrase,
} from "./vocabulary-words.svelte.js";

export interface Relate {
  /** Rolling-mean window in minutes, or null for none. */
  smooth: number | null;
  /** Mean-and-standard-deviation window in minutes, or null for none. */
  sd: number | null;
  trend: boolean;
  /** The trend line's 95% confidence interval, drawn as a band. */
  confidence: boolean;
  /** Glucose under `event`: the change from each event's start. */
  fromStart: boolean;
}

/** A signal the member placed. Its mark and relate options are kept per lens. */
export interface PlacedSignal {
  id: SignalId;
  marks: Partial<Record<LensId, string>>;
  relate: Partial<Record<LensId, Relate>>;
}

/** Two placed signals combined slot by slot, under the lens it was made in. */
export interface Combo {
  key: number;
  lens: LensId;
  a: SignalId;
  b: SignalId;
  op: CombineOp;
  mark?: string;
}

/** A lane is one track of the chart: the shared lane of a family, or one signal's own. */
export interface Lane {
  id: string;
  family: Family;
  own: boolean;
  signals: SignalId[];
}

export interface FoodRef {
  id: string;
  name: string;
}

/** A group of events under the `event` lens; becomes one cohort of the `event_response` query. */
export interface Moment {
  key: number;
  what: AnchorId;
  timeOfDay?: { fromMinute: number; toMinute: number };
  weekdays?: Weekday[];
  grams?: { min?: number; max?: number };
  /** An empty list is a food narrowing whose food is still to be picked; it is not sent. */
  foods?: FoodRef[];
  foodCategory?: string;
  /** Minutes from the last carbs before the event to the event. */
  minutesSinceMeal?: Bounds;
  /** Glucose at the event, whole mg/dL: the spec's unit for every tenant. */
  startGlucose?: Bounds;
  /** Insulin on board at the event, U. */
  insulinOnBoard?: Bounds;
  /**
   * Every event of the anchor that no other group of that anchor takes in: the API's `others`
   * group. It takes no narrowing of its own.
   */
  everythingElse?: boolean;
}

/** An inclusive range; either end may be missing. */
export interface Bounds {
  min?: number;
  max?: number;
}

/** A condition on the state at the event, each sent under its own name. */
export type ConditionKind = "minutesSinceMeal" | "startGlucose" | "insulinOnBoard";

export type MomentPatch = Partial<Omit<Moment, "key" | "everythingElse">>;

export interface DateSpan {
  /** A local date, yyyy-MM-dd. */
  from: string;
  /** A local date, yyyy-MM-dd, counted. */
  to: string;
}

/** What a day had, as the `days` parameter takes it. */
export interface DayFilter {
  kind: DayKind;
  minCarbs?: number;
  maxCarbs?: number;
}

/** Which event figure applies to which anchors: the catalogue's `x-eventFigures`. */
export type EventFigures = Record<string, readonly string[]>;

/** The letters of the groups of events, A to F. */
export const GROUP_LETTERS = ["A", "B", "C", "D", "E", "F"];

/**
 * The most groups of events drawn over one another. Overlaid bands of more groups cannot be told
 * apart however distinct their colours, so from one more the chart is a grid of small charts, one
 * for each group. A rule of reading, not of colour: the engine has more group hues than this.
 */
const MAX_OVERLAID_GROUPS = 3;

/**
 * The `group` the panels of one chart's small multiples carry, so every page that draws the report
 * lays them out as one grid with one scale. A report of more than one chart gives each its own.
 */
const SMALL_MULTIPLES_GROUP = "groups";

export interface EventOptions {
  before: number;
  after: number;
  isolatedOnly: boolean;
  requireCorroboration: boolean;
  comparison: DateSpan | null;
  /** The curve over time, or the events one by one. */
  show: EventShow;
  /** Each event: the figure up, and what it lies along. */
  up: Outcome;
  along: Along;
  /** Each event: the least-squares line through the points. */
  fit: boolean;
  /** Spread: the figure counted. */
  figure: Outcome;
  /** When: by hour of day or by weekday. */
  when: WhenAxis;
}

export interface WorkspaceState {
  title: string;
  /** The chart's own range in hours, or null for the report's. */
  range: number | null;
  lens: LensId;
  placed: PlacedSignal[];
  lanes: Lane[];
  combos: Combo[];
  moments: Moment[];
  dayGroups: Weekday[][];
  /** Days by what happened: those days against all other days, in place of the weekday groups. */
  dayFilter: DayFilter | null;
  findLag: boolean;
  leaveOut: Record<LeaveOutId, boolean>;
  /** Only time this profile was active, or null for all time. */
  profileName: string | null;
  event: EventOptions;
}

/** A preset starting state. */
export interface Starter {
  id: string;
  /** The heading the starter list puts it under. */
  group: StarterGroup;
  lens: LensId;
  rangeHours: number;
  signals: { id: SignalId; relate?: Partial<Relate>; mark?: string }[];
  moments?: Omit<Moment, "key">[];
  dayGroups?: Weekday[][];
  dayFilter?: DayFilter;
  findLag?: boolean;
  event?: Partial<EventOptions>;
}

export type CaptionKind = "signals" | "lens" | "range" | "groups" | "options";

export interface CaptionPart {
  kind: CaptionKind;
  text: string;
  /** What the caption puts before the part. */
  before: string;
}

export type ClauseKind = "signals" | "lens" | "range";

/** Stands for a part of a caption's clause inside the message that lays the clause out. */
export const CLAUSE_MARKS: Record<ClauseKind, string> = {
  signals: "\uE000",
  lens: "\uE001",
  range: "\uE002",
};

const CLAUSE_KINDS: readonly ClauseKind[] = ["signals", "lens", "range"];

function clauseMessage(withSignals: boolean): string {
  const { signals, lens, range } = CLAUSE_MARKS;
  if (withSignals) {
    // @wc-include
    // @wc-context: caption-clause
    return `${signals} ${lens} ${range}`;
  }
  // @wc-include
  // @wc-context: caption-clause-without-signals
  return `${lens} ${range}`;
}

/**
 * The parts of a caption's clause in the order the language puts them, each with the text before
 * it.
 */
export interface ClauseLayout {
  slots: { kind: ClauseKind; before: string }[];
  /** What the message puts after its last part. */
  after: string;
}

/**
 * Reads the order of `kinds` and the text between them from a clause message. A message that holds
 * a part twice or not at all is not a layout of those parts, so the English one is used.
 */
export function parseClauseLayout(message: string, kinds: readonly ClauseKind[]): ClauseLayout {
  const slots: ClauseLayout["slots"] = [];
  let before = "";
  for (const piece of message.split(/([\uE000-\uE002])/)) {
    const kind = CLAUSE_KINDS.find((k) => CLAUSE_MARKS[k] === piece);
    if (kind) {
      slots.push({ kind, before });
      before = "";
    } else before = piece;
  }
  const exact =
    slots.length === kinds.length &&
    kinds.every((k) => slots.filter((slot) => slot.kind === k).length === 1);
  return exact
    ? { slots, after: before }
    : { slots: kinds.map((kind, i) => ({ kind, before: i === 0 ? "" : " " })), after: "" };
}

function clauseLayout(withSignals: boolean): ClauseLayout {
  return parseClauseLayout(
    clauseMessage(withSignals),
    withSignals ? CLAUSE_KINDS : CLAUSE_KINDS.filter((k) => k !== "signals")
  );
}

/** Where a moment's events land in the result: a layer, and the cohort (from 1) inside it. */
export interface CohortRef {
  layer: string;
  cohort: number;
}

/** A control's state before it is used: why it cannot be used now, or null. */
export type Reason = string | null;

export interface SignalOption {
  id: SignalId;
  placed: boolean;
  /** Why the signal cannot be placed now; null when it can, or is placed. */
  reason: Reason;
}

/** A signal as the catalogue lists it under the chart's lens and range. */
export interface CatalogueEntry {
  id: SignalId;
  placed: boolean;
  /** The chart's lens draws it. */
  drawable: boolean;
  /** The reader's access cannot read any of its cells. */
  noAccess: boolean;
  /** Why the reader cannot read it: the scopes its cells need; null when it can. */
  accessReason: Reason;
  /**
   * The longest range it is drawn over: under the chart's lens when that draws it, else under any
   * lens. Null when that is the longest range a report covers, so the range does not limit it.
   */
  upTo: number | null;
  /** The chart's lens draws it, but not over a range as long as the chart's. */
  needsShorter: boolean;
  /**
   * Why it cannot be placed now: under the chart's lens when that draws it, for any reason but the
   * range; else why switching to the first other lens that draws it cannot place it. Null when it
   * can, or is placed.
   */
  reason: Reason;
  /** The lenses the reader can read it under, other than the chart's. */
  otherLenses: LensId[];
}

/**
 * Signals the chart's lens draws that need a range of at most `hours`, and the longest preset that
 * fits.
 */
export interface RangeNeed {
  hours: number;
  signals: SignalId[];
  preset: RangeOption | null;
}

export interface RangeOption {
  id: RangePresetId;
  label: string;
  hours: number;
  reason: Reason;
}

/** What the spec builder produced, with the spec layer ids each primitive became. */
export interface Built {
  spec: Record<string, unknown> | null;
  panels: Record<string, unknown>[];
  signalLayers: Partial<Record<SignalId, string[]>>;
  comboLayers: Record<number, string[]>;
  momentCohorts: CohortRef[][];
  dayGroupLayers: string[][];
  tracks: number;
  layers: number;
  /** One key for each dataset query, as the run cache counts reads. */
  reads: string[];
  /** The range the chart was built for. */
  hours: number;
}

/** What the report gives a chart: its range, and the room left in the report. */
export interface WorkspaceHost {
  reportHours(): number;
  /** Why the chart, built as given, does not fit the report; null when it does. */
  budget(built: Built): Reason;
}

/**
 * The most groups of days a typical day compares. More bands over one day cannot be told apart; a
 * rule of reading the web keeps, not a limit of the engine.
 */
const MAX_DAY_GROUPS = 3;
const OVERFLOW_HEIGHT = 0.75;

const NO_RELATE: Relate = {
  smooth: null,
  sd: null,
  trend: false,
  confidence: false,
  fromStart: false,
};

let nextKey = 0;

/** A key unique in the page, for blocks, moments and combinations. */
export function freshKey(): number {
  return nextKey++;
}

/** Keeps `freshKey` from giving out a key a restored report already holds. */
export function reserveKey(key: number) {
  nextKey = Math.max(nextKey, key + 1);
}

/** The API's defaults for leaving time out, from the catalogue when it gives them. */
export function leaveOutDefaults(vocab: Vocabulary): Record<LeaveOutId, boolean> {
  const properties: Record<string, { default?: unknown }> | undefined =
    vocab.catalogue.datasets.find((d) => d.name === vocab.eventDataset)?.parameters?.properties;
  return Object.fromEntries(
    vocab.leaveOuts.map((l) => [l.id, properties?.[l.parameter]?.default === true])
  );
}

/** The catalogue's `x-eventFigures.figures`: each figure with the anchors it applies to. */
function eventFiguresOf(vocab: Vocabulary): EventFigures {
  const params: unknown = vocab.catalogue.datasets.find(
    (d) => d.name === vocab.eventDataset
  )?.parameters;
  const figures = objectAt(objectAt(params, "x-eventFigures"), "figures") ?? {};
  const out: EventFigures = {};
  for (const [key, value] of Object.entries(figures))
    if (Array.isArray(value))
      out[key] = value.filter((v: unknown): v is string => typeof v === "string");
  return out;
}

function emptyState(vocab: Vocabulary, defaults: Record<LeaveOutId, boolean>): WorkspaceState {
  const windows = vocab.windows;
  return {
    title: "",
    range: null,
    lens: vocab.lenses[0] ?? "",
    placed: [],
    lanes: [],
    combos: [],
    moments: [{ key: freshKey(), what: vocab.firstAnchor }],
    dayGroups: [[...vocab.weekdays]],
    dayFilter: null,
    findLag: false,
    leaveOut: { ...defaults },
    profileName: null,
    event: {
      before: windows.defaultBefore,
      after: windows.defaultAfter,
      isolatedOnly: false,
      requireCorroboration: false,
      comparison: null,
      show: CURVE,
      up: vocab.outcomes[0]?.id ?? "",
      along: vocab.alongs[0] ?? "",
      fit: true,
      figure: vocab.outcomes[0]?.id ?? "",
      when: vocab.whenAxes[0] ?? "",
    },
  };
}

/** A state with nothing in it, which a workspace holds only until its constructor sets its own. */
function blankState(): WorkspaceState {
  return {
    title: "",
    range: null,
    lens: "",
    placed: [],
    lanes: [],
    combos: [],
    moments: [],
    dayGroups: [],
    dayFilter: null,
    findLag: false,
    leaveOut: {},
    profileName: null,
    event: {
      before: 0,
      after: 0,
      isolatedOnly: false,
      requireCorroboration: false,
      comparison: null,
      show: CURVE,
      up: "",
      along: "",
      fit: true,
      figure: "",
      when: "",
    },
  };
}

function relateOf(placed: PlacedSignal, lens: LensId): Relate {
  return { ...NO_RELATE, ...placed.relate[lens] };
}

function markChoices(placed: PlacedSignal, lens: LensId, cell: Cell) {
  return relateOf(placed, lens).fromStart && cell.fromStartMarks ? cell.fromStartMarks : cell.marks;
}

function markOf(placed: PlacedSignal, lens: LensId, cell: Cell): MarkChoice | undefined {
  const choices = markChoices(placed, lens, cell);
  return choices.find((m) => m.mark === placed.marks[lens]) ?? choices[0];
}

/** Why a third signal cannot go on a chart of one signal against another. */
function againstFull(): string {
  return "This view shows two signals. Remove one first.";
}

/** The signals drawn under the state's lens, in placement order: under `against`, the first two. */
function shownSignals(state: WorkspaceState, vocab: Vocabulary): SignalId[] {
  const available = state.placed.map((p) => p.id).filter((id) => vocab.cellOf(state.lens, id));
  return state.lens === "against" ? available.slice(0, 2) : available;
}

/** The combinations drawn: those of the lens whose two sources are drawn. */
function shownCombos(state: WorkspaceState, vocab: Vocabulary): Combo[] {
  if (state.lens === "against") return [];
  const shown = shownSignals(state, vocab);
  return state.combos.filter(
    (c) => c.lens === state.lens && shown.includes(c.a) && shown.includes(c.b)
  );
}

/** The lanes drawn: the state's lanes with only their shown signals, empty ones left out. */
function shownLanes(state: WorkspaceState, vocab: Vocabulary): Lane[] {
  const shown = shownSignals(state, vocab);
  return state.lanes
    .map((l) => ({ ...l, signals: l.signals.filter((s) => shown.includes(s)) }))
    .filter((l) => l.signals.length > 0);
}

/** The unit a placed signal takes an axis in under the lens; null for none. */
function axisUnit(state: WorkspaceState, vocab: Vocabulary, id: SignalId): string | null {
  const cell = vocab.cellOf(state.lens, id);
  const placed = state.placed.find((p) => p.id === id);
  if (!cell || !placed) return null;
  const mark = markOf(placed, state.lens, cell);
  // A count the engine gives no unit takes no unit of a track's two.
  return (mark && !vocab.hasAxis(mark.mark)) || !cell.unit ? null : cell.unit;
}

/**
 * The tracks a lane becomes: a track has at most two units, so the signals of a third unit go on a
 * track of their own below.
 */
function laneTracks(state: WorkspaceState, vocab: Vocabulary, lane: Lane): SignalId[][] {
  const tracks: { units: string[]; signals: SignalId[] }[] = [];
  for (const id of lane.signals) {
    const unit = axisUnit(state, vocab, id);
    let track = tracks.find(
      (t) => unit === null || t.units.includes(unit) || t.units.length < vocab.maxUnitsPerTrack
    );
    if (!track) {
      track = { units: [], signals: [] };
      tracks.push(track);
    }
    if (unit !== null && !track.units.includes(unit)) track.units.push(unit);
    track.signals.push(id);
  }
  return tracks.map((t) => t.signals);
}

function roundWindow(minutes: number, grid: number): number {
  return Math.ceil(minutes / grid) * grid;
}

function laneHeight(vocab: Vocabulary, lane: Lane): number {
  return vocab.laneHeight(lane.family);
}

function bounds(b: Bounds | undefined): Bounds | undefined {
  if (!b || (b.min === undefined && b.max === undefined)) return undefined;
  return {
    ...(b.min !== undefined ? { min: b.min } : {}),
    ...(b.max !== undefined ? { max: b.max } : {}),
  };
}

/** Whether a moment narrows its events at all: a filter or a condition. */
function isNarrowed(moment: Moment, vocab: Vocabulary): boolean {
  return !moment.everythingElse && Object.keys(cohortJson(moment, vocab)).length > 1;
}

/** A moment as one cohort of the `event_response` query. */
function cohortJson(moment: Moment, vocab: Vocabulary): Record<string, unknown> {
  if (moment.everythingElse) return { anchor: moment.what, others: true };
  const meal = vocab.mealNarrowing(moment.what);
  const foods =
    meal && moment.foods && moment.foods.length > 0 ? moment.foods.map((f) => f.id) : undefined;
  const grams = meal ? bounds(moment.grams) : undefined;
  const sinceMeal = bounds(moment.minutesSinceMeal);
  const glucose = bounds(moment.startGlucose);
  const iob = bounds(moment.insulinOnBoard);
  return {
    anchor: moment.what,
    ...(moment.timeOfDay ? { timeOfDay: moment.timeOfDay } : {}),
    ...(moment.weekdays && moment.weekdays.length > 0 && moment.weekdays.length < 7
      ? { dayOfWeek: moment.weekdays }
      : {}),
    ...(grams ? { grams } : {}),
    ...(foods ? { foods } : {}),
    ...(meal && moment.foodCategory?.trim() ? { foodCategory: moment.foodCategory.trim() } : {}),
    ...(sinceMeal ? { minutesSinceMeal: sinceMeal } : {}),
    ...(glucose ? { startGlucose: glucose } : {}),
    ...(iob ? { insulinOnBoard: iob } : {}),
  };
}

/** Whether a figure or axis applies to every group's anchor, by the catalogue. */
function appliesToAll(figures: EventFigures, id: string, moments: Moment[]): boolean {
  const anchors = figures[id];
  return !!anchors && moments.every((m) => anchors.includes(m.what));
}

/** The figures that apply to every group, by the catalogue's `x-eventFigures`. */
function outcomesFor(
  vocab: Vocabulary,
  moments: Moment[],
  forSpread: boolean,
  figures: EventFigures
) {
  return vocab.outcomes.filter(
    (o) => (forSpread || !o.spreadOnly) && appliesToAll(figures, o.id, moments)
  );
}

/** What each event can lie along, for these groups. */
function alongsFor(vocab: Vocabulary, moments: Moment[], figures: EventFigures): Along[] {
  return vocab.alongs.filter((a) => appliesToAll(figures, a, moments));
}

/** A chosen figure, or the first that applies when it does not. */
function pickOutcome(
  vocab: Vocabulary,
  moments: Moment[],
  chosen: Outcome,
  forSpread: boolean,
  figures: EventFigures
): Outcome {
  const list = outcomesFor(vocab, moments, forSpread, figures);
  return list.find((o) => o.id === chosen)?.id ?? list[0]?.id ?? chosen;
}

function pickAlong(
  vocab: Vocabulary,
  moments: Moment[],
  chosen: Along,
  figures: EventFigures
): Along {
  const list = alongsFor(vocab, moments, figures);
  return list.find((a) => a === chosen) ?? list[0] ?? chosen;
}

/** The cohorts of the moments, one for each, in order. */
function eventCohorts(
  moments: Moment[],
  vocab: Vocabulary
): {
  cohorts: Record<string, unknown>[];
  numbers: number[];
} {
  return {
    cohorts: moments.map((m) => cohortJson(m, vocab)),
    numbers: moments.map((_, i) => i + 1),
  };
}

/** The leave-out parameters that differ from the API's defaults, and the profile. */
function leaveOutParameters(
  state: WorkspaceState,
  vocab: Vocabulary,
  defaults: Record<LeaveOutId, boolean>
): Record<string, unknown> {
  const out: Record<string, unknown> = {};
  for (const l of vocab.leaveOuts)
    if (state.leaveOut[l.id] !== defaults[l.id]) out[l.parameter] = state.leaveOut[l.id];
  if (state.profileName?.trim()) out.profileName = state.profileName.trim();
  return out;
}

/** The parameters of the `event_response` query: groups, window and options. */
export function eventParameters(
  state: WorkspaceState,
  vocab: Vocabulary,
  defaults: Record<LeaveOutId, boolean>
): Record<string, unknown> {
  const rise = state.moments.some((m) => !m.everythingElse && vocab.corroborates(m.what));
  return {
    cohorts: eventCohorts(state.moments, vocab).cohorts,
    minutesBefore: state.event.before,
    minutesAfter: state.event.after,
    ...(state.event.isolatedOnly ? { isolatedOnly: true } : {}),
    ...(rise && state.event.requireCorroboration ? { requireCorroboration: true } : {}),
    ...(state.event.comparison ? { comparisonRange: state.event.comparison } : {}),
    ...leaveOutParameters(state, vocab, defaults),
  };
}

export interface BuildContext {
  vocab: Vocabulary;
  rangeHours: number;
  leaveOut: Record<LeaveOutId, boolean>;
  figures: EventFigures;
  clock?: (minute: number) => string;
}

/** What a day had, as words that begin a sentence: "Days with a low". */
export function dayFilterText(f: DayFilter, clock: (minute: number) => string = clockText): string {
  switch (f.kind) {
    case "exercise":
      return "Days with exercise";
    case "illness":
      return "Days with illness";
    case "low":
      return "Days with a low";
    case "lowOvernight":
      return `Days with a low from ${clock(0)} to ${clock(360)}`;
    case "carbs": {
      const b = boundsText({ min: f.minCarbs, max: f.maxCarbs }, "g");
      return b ? `Days with ${b} of carbs` : "Days by total carbs";
    }
    default:
      return f.kind;
  }
}

/** What a day had, as words inside a sentence: "days with a low". */
export function dayFilterPhrase(
  f: DayFilter,
  clock: (minute: number) => string = clockText
): string {
  switch (f.kind) {
    case "exercise":
      // @wc-include
      return "days with exercise";
    case "illness":
      // @wc-include
      return "days with illness";
    case "low":
      // @wc-include
      return "days with a low";
    case "lowOvernight":
      // @wc-include
      return `days with a low from ${clock(0)} to ${clock(360)}`;
    case "carbs": {
      const b = boundsText({ min: f.minCarbs, max: f.maxCarbs }, "g");
      // @wc-include
      return b ? `days with ${b} of carbs` : "days by total carbs";
    }
    default:
      return f.kind;
  }
}

/**
 * The spec of a chart, and which layers each primitive became. Pure, so a change can be tried
 * before it is kept.
 */
function build(state: WorkspaceState, ctx: BuildContext): Built {
  const vocab = ctx.vocab;
  const signalLayers: Partial<Record<SignalId, string[]>> = {};
  const comboLayers: Record<number, string[]> = {};
  const momentCohorts: CohortRef[][] = state.moments.map(() => []);
  const dayFilterOn =
    state.dayFilter !== null && (state.lens === "typical_day" || state.lens === "daily");
  const dayGroupLayers: string[][] = dayFilterOn ? [[], []] : state.dayGroups.map(() => []);
  const reads: string[] = [];
  const empty: Built = {
    spec: null,
    panels: [],
    signalLayers,
    comboLayers,
    momentCohorts,
    dayGroupLayers,
    tracks: 0,
    layers: 0,
    reads: [],
    hours: ctx.rangeHours,
  };
  const shown = shownSignals(state, vocab);
  const placedOf = (id: SignalId) => state.placed.find((p) => p.id === id)!;
  const read = (dataset: Record<string, unknown>) => {
    const key = JSON.stringify(dataset);
    if (!reads.includes(key)) reads.push(key);
  };
  const own = (id: SignalId, layer: string) => (signalLayers[id] ??= []).push(layer);

  // More groups than the engine has hues: one small chart for each group, each its own panel.
  if (state.lens === "event" && state.moments.length > MAX_OVERLAID_GROUPS) {
    const panels: Record<string, unknown>[] = [];
    let tracks = 0;
    let layers = 0;
    state.moments.forEach((m, g) => {
      const one = build({ ...state, moments: [m] }, ctx);
      const suffix = (id: unknown) => `${String(id)}-g${g + 1}`;
      const rename = (layer: Record<string, unknown>) => ({ ...layer, id: suffix(layer.id) });
      for (const panel of one.panels) {
        const given: unknown = panel.tracks;
        const t = (Array.isArray(given) ? given : []).map((track: Record<string, unknown>) => {
          const layers: unknown = track.layers;
          return { ...track, layers: (Array.isArray(layers) ? layers : []).map(rename) };
        });
        panels.push({
          ...panel,
          id: `chart-${g + 1}`,
          group: SMALL_MULTIPLES_GROUP,
          tracks: t,
        });
      }
      for (const sig of vocab.signals) {
        const ids = one.signalLayers[sig.id];
        if (ids) (signalLayers[sig.id] ??= []).push(...ids.map(suffix));
      }
      momentCohorts[g] = one.momentCohorts[0].map((c) => ({ layer: suffix(c.layer), cohort: 1 }));
      for (const r of one.reads) if (!reads.includes(r)) reads.push(r);
      tracks = Math.max(tracks, one.tracks);
      layers = Math.max(layers, one.layers);
    });
    if (panels.length === 0) return empty;
    return {
      spec: {
        version: 1,
        ...(state.title.trim() ? { title: state.title.trim() } : {}),
        range: { hours: ctx.rangeHours },
        panels,
      },
      panels,
      signalLayers,
      comboLayers,
      momentCohorts,
      dayGroupLayers,
      tracks,
      layers,
      reads,
      hours: ctx.rangeHours,
    };
  }

  const report = (panels: Record<string, unknown>[]) => ({
    version: 1,
    ...(state.title.trim() ? { title: state.title.trim() } : {}),
    range: { hours: ctx.rangeHours },
    panels,
  });
  const finish = (panels: Record<string, unknown>[], tracks: number, layers: number): Built => ({
    spec: report(panels),
    panels,
    signalLayers,
    comboLayers,
    momentCohorts,
    dayGroupLayers,
    tracks,
    layers,
    reads,
    hours: ctx.rangeHours,
  });

  const datasetOf = (cell: Cell, extra: Record<string, unknown> = {}): Record<string, unknown> => ({
    name: cell.dataset,
    ...cell.parameters,
    ...(cell.leaveOut && (state.lens === "typical_day" || state.lens === "event")
      ? leaveOutParameters(state, vocab, ctx.leaveOut)
      : {}),
    ...extra,
  });

  if (state.lens === "against") {
    if (shown.length < 2) return empty;
    const [a, b] = shown.map((id) => vocab.cellOf("against", id)!);
    const source = (cell: Cell) => ({
      dataset: datasetOf(cell),
      field: cell.field,
    });
    read(datasetOf(a));
    read(datasetOf(b));
    const derived = (op: string) => ({ op, a: source(a), b: source(b) });
    const panels: Record<string, unknown>[] = [
      {
        id: "chart",
        kind: "chart",
        grid: vocab.againstGridMinutes,
        tracks: [
          {
            id: "against",
            layers: [{ id: "scatter", derived: derived("scatter"), mark: "points" }],
          },
        ],
      },
    ];
    for (const id of shown) own(id, "scatter");
    if (state.findLag) {
      panels.push({
        id: "lag",
        kind: "chart",
        grid: vocab.againstGridMinutes,
        tracks: [
          {
            id: "lag",
            layers: [{ id: "lag", derived: derived("lag_correlation"), mark: "line" }],
          },
        ],
      });
      for (const id of shown) own(id, "lag");
    }
    return finish(panels, 1, panels.length);
  }

  if (state.lens === "event" && state.event.show !== "curve") {
    const { comparisonRange: _comparison, ...params } = eventParameters(state, vocab, ctx.leaveOut);
    const groups = state.moments.length;
    const counts = state.moments.map((_, i) => `events${i + 1}`);
    const layers: Record<string, unknown>[] = [];
    if (state.event.show === "each") {
      const up = pickOutcome(vocab, state.moments, state.event.up, false, ctx.figures);
      const along = pickAlong(vocab, state.moments, state.event.along, ctx.figures);
      state.moments.forEach((_, i) => {
        const dataset = { name: vocab.showDataset("each"), ...params, group: i + 1 };
        read(dataset);
        layers.push({
          id: `each-${i + 1}`,
          dataset,
          mark: "points",
          bindings: {
            x: along,
            y: [up],
            ...(state.event.fit && vocab.lineAlong(along) ? { fit: `${up}Fit` } : {}),
          },
        });
        momentCohorts[i].push({ layer: `each-${i + 1}`, cohort: i + 1 });
      });
    } else {
      const spread = state.event.show === "spread";
      const dataset = spread
        ? {
            name: vocab.showDataset("spread"),
            ...params,
            outcome: pickOutcome(vocab, state.moments, state.event.figure, true, ctx.figures),
          }
        : { name: vocab.showDataset("when"), ...params };
      read(dataset);
      layers.push({
        id: "events",
        dataset,
        mark: "bars",
        bindings: {
          x: spread ? "range" : state.event.when,
          y: counts.slice(0, groups),
        },
      });
      state.moments.forEach((_, i) => momentCohorts[i].push({ layer: "events", cohort: i + 1 }));
    }
    const panel = {
      id: "chart",
      kind: "chart",
      tracks: [{ id: "events", layers }],
    };
    return finish([panel], 1, layers.length);
  }

  const lanes = shownLanes(state, vocab);
  if (lanes.length === 0) return empty;
  let grid: number | undefined;
  let layerCount = 0;
  const useGrid = () => {
    if (state.lens === "timeline") grid = vocab.timelineGrid(ctx.rangeHours);
  };
  if (state.lens === "timeline" && vocab.timelineGridded(ctx.rangeHours)) useGrid();
  const windowOf = (minutes: number) =>
    state.lens === "timeline" ? roundWindow(minutes, grid!) : minutes;

  const layersFor = (ids: SignalId[]): Record<string, unknown>[] => {
    const layers: Record<string, unknown>[] = [];
    const spans = ids.filter((id) => vocab.cellOf(state.lens, id)?.spanKind);
    for (const id of ids) {
      const placed = placedOf(id);
      const cell = vocab.cellOf(state.lens, id)!;
      const relate = relateOf(placed, state.lens);
      const mark = markOf(placed, state.lens, cell)!;

      if (cell.spanKind) {
        if (id !== spans[0]) continue;
        const dataset = datasetOf(cell, {
          kinds: spans.map((s) => vocab.cellOf(state.lens, s)!.spanKind),
        });
        read(dataset);
        layers.push({
          id: "spans",
          dataset,
          mark: mark.mark,
          bindings: bindingsOf(mark),
        });
        for (const s of spans) own(s, "spans");
        continue;
      }

      const sourceField =
        relate.fromStart && cell.fromStartField ? cell.fromStartField : cell.field;
      const add = (layerId: string, dataset: Record<string, unknown>) => {
        read(dataset);
        layers.push({
          id: layerId,
          dataset,
          mark: mark.mark,
          bindings: bindingsOf(mark),
        });
        own(id, layerId);
        const source = { dataset, field: sourceField };
        if (relate.sd !== null && cell.smooth.length > 0) {
          useGrid();
          layers.push({
            id: `${layerId}-sd`,
            derived: { op: "band_sd", minutes: windowOf(relate.sd), a: source },
            mark: "band",
          });
          own(id, `${layerId}-sd`);
        }
        if (relate.smooth !== null && cell.smooth.length > 0) {
          useGrid();
          layers.push({
            id: `${layerId}-smooth`,
            derived: {
              op: "rolling_mean",
              minutes: windowOf(relate.smooth),
              a: source,
            },
            mark: "line",
          });
          own(id, `${layerId}-smooth`);
        }
        if (relate.trend && cell.trend) {
          layers.push({
            id: `${layerId}-trend`,
            derived: {
              op: "trend",
              ...(relate.confidence ? { confidence: true } : {}),
              a: source,
            },
            mark: relate.confidence ? "band" : "line",
          });
          own(id, `${layerId}-trend`);
        }
      };

      if (dayFilterOn && cell.happened && state.dayFilter) {
        const filter = state.dayFilter;
        const sets = [filter, { ...filter, others: true }];
        sets.forEach((days, g) => {
          const before = layers.length;
          add(`${id}-${g + 1}`, datasetOf(cell, { days }));
          dayGroupLayers[g].push(...layers.slice(before).map((l) => String(l.id)));
        });
        continue;
      }

      if (state.lens === "typical_day" && cell.weekdays && !dayFilterOn) {
        state.dayGroups.forEach((days, g) => {
          const layerId = state.dayGroups.length > 1 ? `${id}-${g + 1}` : id;
          const dataset = datasetOf(cell, days.length < 7 ? { dayOfWeek: days } : {});
          const before = layers.length;
          add(layerId, dataset);
          dayGroupLayers[g].push(...layers.slice(before).map((l) => String(l.id)));
        });
        continue;
      }

      if (state.lens === "event") {
        add(id, datasetOf(cell, eventParameters(state, vocab, ctx.leaveOut)));
        eventCohorts(state.moments, vocab).numbers.forEach((cohort, i) =>
          momentCohorts[i].push({ layer: id, cohort })
        );
        continue;
      }

      add(id, datasetOf(cell));
    }
    return layers;
  };

  const tracks: Record<string, unknown>[] = [];
  for (const lane of lanes) {
    laneTracks(state, vocab, lane).forEach((signals, i) => {
      const layers = layersFor(signals);
      layerCount += layers.length;
      tracks.push({
        id: i === 0 ? lane.id : `${lane.id}-${i + 1}`,
        height: i === 0 ? laneHeight(vocab, { ...lane, signals }) : OVERFLOW_HEIGHT,
        layers,
      });
    });
  }

  for (const combo of shownCombos(state, vocab)) {
    const cellA = vocab.cellOf(state.lens, combo.a)!;
    const cellB = vocab.cellOf(state.lens, combo.b)!;
    const source = (cell: Cell) => {
      const dataset = datasetOf(cell);
      read(dataset);
      return { dataset, field: cell.field };
    };
    useGrid();
    const layerId = `combo-${combo.key}`;
    tracks.push({
      id: layerId,
      height: 1,
      layers: [
        {
          id: layerId,
          derived: { op: combo.op, a: source(cellA), b: source(cellB) },
          mark: combo.mark ?? "line",
        },
      ],
    });
    comboLayers[combo.key] = [layerId];
    layerCount += 1;
  }

  const panel = {
    id: "chart",
    kind: "chart",
    ...(grid !== undefined && !overDays(vocab.catalogue, tracks) ? { grid } : {}),
    tracks,
  };
  return finish([panel], tracks.length, layerCount);
}

/** Whether every layer of these tracks lies along days, which have one slot each and take no grid. */
function overDays(catalogue: CustomReportCatalogue, tracks: Record<string, unknown>[]): boolean {
  const at = (value: unknown, key: string): unknown => Reflect.get(Object(value), key);
  return tracks.every((track) => {
    const layers: unknown = track.layers;
    return (
      Array.isArray(layers) &&
      layers.every((layer: unknown) => {
        const x = at(at(layer, "bindings"), "x");
        const name = at(at(layer, "dataset"), "name");
        return (
          catalogue.datasets.find((d) => d.name === name)?.fields.find((f) => f.name === x)
            ?.kind === "day"
        );
      })
    );
  });
}

export function minusText(a: string, b: string): string {
  // @wc-include
  return `${a} minus ${b}`;
}

export function dividedByText(a: string, b: string): string {
  // @wc-include
  return `${a} divided by ${b}`;
}

/** A combination of two signals, as words that begin a sentence: "Glucose minus insulin on board". */
export function comboLabel(combo: Pick<Combo, "a" | "b" | "op">): string {
  const a = signalLabel(combo.a);
  const b = signalPhrase(combo.b);
  return combo.op === "difference" ? minusText(a, b) : dividedByText(a, b);
}

/** A combination of two signals, as words inside a sentence: "glucose minus insulin on board". */
export function comboPhrase(combo: Pick<Combo, "a" | "b" | "op">): string {
  const a = signalPhrase(combo.a);
  const b = signalPhrase(combo.b);
  return combo.op === "difference" ? minusText(a, b) : dividedByText(a, b);
}

function weekdayLabel(day: Weekday, weekdays: readonly Weekday[]): string {
  return weekdayName(day, weekdays);
}

export function againstText(a: string, b: string): string {
  // @wc-include
  return `${a} against ${b}`;
}

export function joinAgainst(items: string[]): string {
  return items.length === 0 ? "" : items.reduce((a, b) => againstText(a, b));
}

export function toText(from: string | number, to: string | number): string {
  // @wc-include
  return `${from} to ${to}`;
}

/** A window that ends on the next day: "22:00 to 06:00, past midnight". */
export function pastMidnightText(from: string, to: string): string {
  return `${from} to ${to}, past midnight`;
}

/**
 * Weekdays as words: runs of three or more as "Monday to Friday". Every day is "every day" inside a
 * sentence and "Every day" at the start of one; the names themselves come cased from the locale.
 */
export function weekdaysText(
  days: Weekday[],
  weekdays: readonly Weekday[],
  position: "inSentence" | "heading" = "inSentence"
): string {
  const order = [...weekdays];
  const sorted = order.filter((d) => days.includes(d));
  if (sorted.length === 7)
    return position === "heading"
      ? dayGroupPresetLabel("everyDay")
      : // @wc-include
        "every day";
  const runs: Weekday[][] = [];
  for (const day of sorted) {
    const last = runs[runs.length - 1];
    if (last && order.indexOf(day) === order.indexOf(last[last.length - 1]) + 1) last.push(day);
    else runs.push([day]);
  }
  return formatList(
    runs.flatMap((run) =>
      run.length >= 3
        ? [toText(weekdayLabel(run[0], weekdays), weekdayLabel(run[run.length - 1], weekdays))]
        : run.map((d) => weekdayLabel(d, weekdays))
    )
  );
}

/** A minute of the day, 0 to 1440, as 24-hour clock time; 1440 is "24:00". */
function clockText(minute: number): string {
  return `${String(Math.floor(minute / 60)).padStart(2, "0")}:${String(minute % 60).padStart(2, "0")}`;
}

/** The end of a window: an end of 0 after a later start is midnight, 1440. */
function endMinute(window: { fromMinute: number; toMinute: number }): number {
  return window.toMinute === 0 && window.fromMinute > 0 ? 1440 : window.toMinute;
}

/** The event window as words that begin a sentence: "60 minutes before to 5 hours after". */
export function windowText(before: number, after: number): string {
  return before === 0
    ? `From the event to ${minutesText(after)} after`
    : // @wc-include
      `${minutesText(before)} before to ${minutesText(after)} after`;
}

/** The event window as words inside a sentence: "from the event to 5 hours after". */
export function windowPhrase(before: number, after: number): string {
  return before === 0
    ? // @wc-include
      `from the event to ${minutesText(after)} after`
    : // @wc-include
      `${minutesText(before)} before to ${minutesText(after)} after`;
}

/**
 * A moment's narrowings, each a phrase that follows its kind of event: "06:00 to 08:30", "on Monday
 * to Friday".
 */
function momentNarrowings(
  moment: Moment,
  clock: (minute: number) => string,
  units: GlucoseUnits,
  vocab: Vocabulary
): string[] {
  const parts: string[] = [];
  if (moment.timeOfDay)
    parts.push(toText(clock(moment.timeOfDay.fromMinute), clock(endMinute(moment.timeOfDay))));
  if (moment.weekdays && moment.weekdays.length > 0 && moment.weekdays.length < 7)
    // @wc-include
    parts.push(`on ${weekdaysText(moment.weekdays, vocab.weekdays)}`);
  if (vocab.mealNarrowing(moment.what)) {
    const g = moment.grams;
    if (g?.min !== undefined && g.max !== undefined)
      // @wc-include
      parts.push(`${g.min} to ${g.max} g`);
    else if (g?.min !== undefined)
      // @wc-include
      parts.push(`at least ${g.min} g`);
    else if (g?.max !== undefined)
      // @wc-include
      parts.push(`at most ${g.max} g`);
    if (moment.foods) {
      const foods = formatList(
        moment.foods.map((f) => f.name),
        "disjunction"
      );
      parts.push(
        moment.foods.length === 0
          ? // @wc-include
            "with a food"
          : // @wc-include
            `with ${foods}`
      );
    }
    if (moment.foodCategory?.trim())
      // @wc-include
      parts.push(`with ${moment.foodCategory.trim()}`);
  }
  const since = sinceMealText(moment.minutesSinceMeal);
  if (since) parts.push(since);
  const glucose = glucoseBoundsText(toDisplay(moment.startGlucose, units), units);
  if (glucose)
    // @wc-include
    parts.push(`glucose ${glucose} at the event`);
  const iob = boundsText(moment.insulinOnBoard, "U");
  if (iob)
    // @wc-include
    parts.push(`insulin on board ${iob} at the event`);
  return parts;
}

/** A moment's narrowings as words inside a sentence; the anchor too when `withAnchor`. */
export function momentText(
  moment: Moment,
  withAnchor: boolean,
  clock: (minute: number) => string,
  units: GlucoseUnits,
  vocab: Vocabulary
): string {
  if (moment.everythingElse)
    return withAnchor
      ? // @wc-include
        `all other ${anchorPhrase(moment.what)}`
      : // @wc-include
        "everything else";
  const parts = momentNarrowings(moment, clock, units, vocab);
  const phrase = anchorPhrase(moment.what);
  if (parts.length === 0)
    return withAnchor
      ? // @wc-include
        `all ${phrase}`
      : // @wc-include
        "all";
  const narrowings = formatList(parts, "unit");
  if (!withAnchor) return narrowings;
  // @wc-include
  // @wc-context: moment-in-sentence
  return `${phrase} ${narrowings}`;
}

/** A moment with its anchor, as words that begin a sentence: "Meals 06:00 to 08:30". */
export function momentHeading(
  moment: Moment,
  clock: (minute: number) => string,
  units: GlucoseUnits,
  vocab: Vocabulary
): string {
  if (moment.everythingElse) return `All other ${anchorPhrase(moment.what)}`;
  const parts = momentNarrowings(moment, clock, units, vocab);
  const narrowings = formatList(parts, "unit");
  return parts.length === 0
    ? `All ${anchorPhrase(moment.what)}`
    : // @wc-include
      // @wc-context: moment-heading
      `${anchorHeading(moment.what)} ${narrowings}`;
}

/** Glucose bounds in mg/dL, in the given display unit. */
export function toDisplay(b: Bounds | undefined, units: GlucoseUnits): Bounds | undefined {
  if (!b) return undefined;
  return {
    ...(b.min !== undefined ? { min: convertToDisplayUnits(b.min, units) } : {}),
    ...(b.max !== undefined ? { max: convertToDisplayUnits(b.max, units) } : {}),
  };
}

/** Glucose bounds in a display unit, as whole mg/dL. */
export function fromDisplay(b: Bounds, units: GlucoseUnits): Bounds {
  return {
    ...(b.min !== undefined ? { min: convertFromDisplayUnits(b.min, units) } : {}),
    ...(b.max !== undefined ? { max: convertFromDisplayUnits(b.max, units) } : {}),
  };
}

/** A range as words: "70 to 180 mg/dL", "at least 2 U". */
export function boundsText(
  b: Bounds | undefined,
  unit: string,
  text: (value: number) => string = String
): string | null {
  if (b?.min !== undefined && b.max !== undefined)
    // @wc-include
    return `${text(b.min)} to ${text(b.max)} ${unit}`;
  if (b?.min !== undefined)
    // @wc-include
    return `at least ${text(b.min)} ${unit}`;
  if (b?.max !== undefined)
    // @wc-include
    return `at most ${text(b.max)} ${unit}`;
  return null;
}

/** {@link boundsText} for glucose bounds already in `units`. */
export function glucoseBoundsText(b: Bounds | undefined, units: GlucoseUnits): string | null {
  return boundsText(b, bgLabel(units), (value) => displayGlucoseText(value, units));
}

function beforeText(minutes: number): string {
  return minutes === 60
    ? // @wc-include
      "hour"
    : minutesText(minutes);
}

/** Time since the last carbs as words inside a sentence: "no carbs in the 4 hours before". */
export function sinceMealText(b: Bounds | undefined): string | null {
  if (!b) return null;
  if (b.min !== undefined && b.max === undefined)
    // @wc-include
    return `no carbs in the ${beforeText(b.min)} before`;
  if (b.max !== undefined && b.min === undefined)
    // @wc-include
    return `carbs in the ${beforeText(b.max)} before`;
  if (b.min !== undefined && b.max !== undefined)
    // @wc-include
    return `the last carbs ${minutesText(b.min)} to ${minutesText(b.max)} before`;
  return null;
}

/**
 * Names in a caption: the first in its form for the start of a sentence, the rest in their form
 * inside one.
 */
function captionList(names: { label: string; phrase: string }[]): string {
  return formatList(names.map((n, i) => (i === 0 ? n.label : n.phrase)));
}

/** Time since the last carbs as words that begin a sentence: "No carbs in the 4 hours before". */
export function sinceMealHeading(b: Bounds | undefined): string | null {
  if (!b) return null;
  if (b.min !== undefined && b.max === undefined)
    return `No carbs in the ${beforeText(b.min)} before`;
  if (b.max !== undefined && b.min === undefined) return `Carbs in the ${beforeText(b.max)} before`;
  if (b.min !== undefined && b.max !== undefined)
    return `The last carbs ${minutesText(b.min)} to ${minutesText(b.max)} before`;
  return null;
}

/** A period as words that follow a verb: "the last 7 days". */
export function lastRangeText(
  hours: number,
  presets: readonly { id: string; hours: number }[]
): string {
  const preset = presets.find((p) => p.hours === hours);
  if (preset)
    // @wc-include
    return `the last ${rangeLabel(preset.id)}`;
  return hours % 24 === 0
    ? // @wc-include
      `the last ${daysText(hours / 24)}`
    : // @wc-include
      `the last ${hoursText(hours)}`;
}

/** A period as words that follow a noun: "over the last 7 days". */
export function rangeText(
  hours: number,
  presets: readonly { id: string; hours: number }[]
): string {
  const preset = presets.find((p) => p.hours === hours);
  if (preset)
    // @wc-include
    return `over the last ${rangeLabel(preset.id)}`;
  return hours % 24 === 0
    ? // @wc-include
      `over the last ${daysText(hours / 24)}`
    : // @wc-include
      `over the last ${hoursText(hours)}`;
}

/**
 * A chart as the member builds it: signals placed in lanes, a lens that folds time, a range, and
 * the lens's moments, day groups and options. It writes an ordinary spec; the API's validator stays
 * the judge of it. Every operation has a reason it cannot be done now, read before the control is
 * used; an operation that is done anyway returns that reason and changes nothing.
 */
export class Workspace {
  state = $state<WorkspaceState>(blankState());

  /** How the caption writes a minute of the day; the UI sets the member's clock format. */
  clock: (minute: number) => string = clockText;

  /** How the caption writes two dates; the UI sets the app's date format. */
  dates: (span: DateSpan) => string = (span) => toText(span.from, span.to);

  readonly #catalogue: CustomReportCatalogue;
  readonly #vocab: Vocabulary;
  readonly #host: WorkspaceHost;
  readonly #leaveOut: Record<LeaveOutId, boolean>;
  readonly #figures: EventFigures;

  readonly built: Built = $derived(build(this.state, this.#context(this.state)));

  constructor(catalogue: CustomReportCatalogue, starter?: Starter, host?: WorkspaceHost) {
    this.#catalogue = catalogue;
    this.#vocab = vocabularyOf(catalogue);
    this.#host = host ?? { reportHours: () => this.#vocab.defaultReportHours, budget: () => null };
    this.#leaveOut = leaveOutDefaults(this.#vocab);
    this.#figures = eventFiguresOf(this.#vocab);
    this.state = emptyState(this.#vocab, this.#leaveOut);
    if (starter) this.load(starter);
  }

  get catalogue(): CustomReportCatalogue {
    return this.#catalogue;
  }

  /** The catalogue's vocabulary: the lenses, signals and kinds of event the chart is built from. */
  get vocab(): Vocabulary {
    return this.#vocab;
  }

  get leaveOutDefaults(): Record<LeaveOutId, boolean> {
    return this.#leaveOut;
  }

  #context(state: WorkspaceState): BuildContext {
    return {
      vocab: this.#vocab,
      rangeHours: this.#hoursOf(state),
      leaveOut: this.#leaveOut,
      figures: this.#figures,
      clock: this.clock,
    };
  }

  #hoursOf(state: WorkspaceState): number {
    return state.range ?? this.#host.reportHours();
  }

  get title(): string {
    return this.state.title;
  }

  set title(value: string) {
    this.state.title = value.slice(0, this.#catalogue.maxTitleLength);
  }

  get lens(): LensId {
    return this.state.lens;
  }

  /** The range the chart draws, its own or the report's. */
  get rangeHours(): number {
    return this.#hoursOf(this.state);
  }

  /** The chart's own range, or null when it takes the report's. */
  get ownRange(): number | null {
    return this.state.range;
  }

  get moments(): Moment[] {
    return this.state.moments;
  }

  get dayGroups(): Weekday[][] {
    return this.state.dayGroups;
  }

  get findLag(): boolean {
    return this.state.findLag;
  }

  get event(): EventOptions {
    return this.state.event;
  }

  get leaveOut(): Record<LeaveOutId, boolean> {
    return this.state.leaveOut;
  }

  get profileName(): string | null {
    return this.state.profileName;
  }

  get maxMoments(): number {
    const max: unknown = this.#catalogue.datasets.find((d) => d.name === this.#vocab.eventDataset)
      ?.parameters?.properties?.cohorts?.maxItems;
    return typeof max === "number" ? max : 1;
  }

  get beforeChoices(): number[] {
    return this.#vocab.windows.before;
  }

  get afterChoices(): number[] {
    return this.#vocab.windows.after;
  }

  /** The signals drawn, in lane order. */
  get shown(): SignalId[] {
    return this.lanes.flatMap((l) => l.signals);
  }

  get combos(): Combo[] {
    return shownCombos(this.state, this.#vocab);
  }

  /**
   * The lanes drawn. Under `against` there are no lanes; the two signals are `shown` in order:
   * along, then up.
   */
  get lanes(): Lane[] {
    return this.state.lens === "against" ? [] : shownLanes(this.state, this.#vocab);
  }

  /** The signals under `against`: the first along the axis, the second up. */
  get againstPair(): SignalId[] {
    return this.state.lens === "against" ? shownSignals(this.state, this.#vocab) : [];
  }

  /** What a chart around an event shows; always the curve under other lenses. */
  get show(): EventShow {
    return this.state.lens === "event" ? this.state.event.show : "curve";
  }

  /** Whether the chart shows the events one by one rather than signals. */
  get eventList(): boolean {
    return this.show !== "curve";
  }

  /** Why a "Show" choice cannot be used now, or null. */
  showReason(show: EventShow): Reason {
    if (show === CURVE || show === this.state.event.show) return null;
    const dataset = this.#vocab.showDataset(show);
    const found = this.#catalogue.datasets.find((d) => d.name === dataset);
    if (!found) return "This report engine cannot show this.";
    if (!found.permitted || found.fields.some((f) => f.scope && !f.permitted))
      return "Your access cannot read treatments, which this needs.";
    return this.#reason((d) => {
      d.event.show = show;
      d.event.comparison = null;
    });
  }

  /**
   * Set when a change of view removed the earlier period, which only the curve over time draws; the
   * view says so until the member changes the period or goes back to the curve. Not saved.
   */
  comparisonDropped = $state(false);

  setShow(show: EventShow): Reason {
    const reason = this.showReason(show);
    if (reason) return reason;
    const had = this.state.event.comparison !== null;
    const done = this.#commit((d) => {
      d.event.show = show;
      if (show !== "curve") d.event.comparison = null;
    });
    if (!done) this.comparisonDropped = show !== "curve" && (had || this.comparisonDropped);
    return done;
  }

  /** Why an earlier period cannot be added now, or null: only the curve over time draws one. */
  get comparisonReason(): Reason {
    return this.eventList ? "Each event, Spread and When show the events of the range only." : null;
  }

  /** Each event: the figures up, and what they lie along, that apply to the groups. */
  get upChoices() {
    return outcomesFor(this.#vocab, this.state.moments, false, this.#figures);
  }

  get alongChoices() {
    return alongsFor(this.#vocab, this.state.moments, this.#figures);
  }

  get figureChoices() {
    return outcomesFor(this.#vocab, this.state.moments, true, this.#figures);
  }

  /** The figure up as drawn: the chosen one, or the first that applies. */
  get up(): Outcome {
    return pickOutcome(this.#vocab, this.state.moments, this.state.event.up, false, this.#figures);
  }

  get along(): Along {
    return pickAlong(this.#vocab, this.state.moments, this.state.event.along, this.#figures);
  }

  /** Whether a line can go through the points: not along the time of day, which wraps at midnight. */
  get fitApplies(): boolean {
    return this.#vocab.lineAlong(this.along);
  }

  get figure(): Outcome {
    return pickOutcome(
      this.#vocab,
      this.state.moments,
      this.state.event.figure,
      true,
      this.#figures
    );
  }

  /** Whether the chart draws one small chart for each group: more groups than hues. */
  get smallMultiples(): boolean {
    return this.state.lens === "event" && this.state.moments.length > MAX_OVERLAID_GROUPS;
  }

  /**
   * Why the reader cannot use an anchor, or null: sleep starts and wake-ups need the sleep
   * permission.
   */
  anchorReason(id: AnchorId): Reason {
    const a = this.#vocab.anchor(id);
    return !a || a.permitted ? null : accessReason(a.scopes);
  }

  /** The engine's one-line note on an anchor ("a site, cannula or pod change"), or null. */
  anchorNote(id: AnchorId): string | null {
    return this.#anchorNotes()[id]?.description ?? null;
  }

  /** The event datasets' notes on each kind of event: the catalogue's `x-eventAnchors`. */
  #anchorNotes(): Partial<Record<string, { description: string | null; rule: string | null }>> {
    const params: unknown = this.#catalogue.datasets.find(
      (d) => d.name === this.#vocab.eventDataset
    )?.parameters;
    const notes = objectAt(params, "x-eventAnchors") ?? {};
    const text = (v: unknown) => (typeof v === "string" && v.trim() ? v : null);
    return Object.fromEntries(
      Object.entries(notes).map(([id, note]) => [
        id,
        {
          description: text(objectAt({ note }, "note")?.description),
          rule: text(objectAt({ note }, "note")?.rule),
        },
      ])
    );
  }

  /** Signals the lens draws whose data the reader's access cannot read. */
  get noAccess(): SignalId[] {
    return this.#vocab.signals
      .filter((s) => this.#vocab.cellOf(this.state.lens, s.id)?.permitted === false)
      .map((s) => s.id);
  }

  /**
   * Why the reader cannot read a signal under the lens: the scopes its data needs; null when it
   * can.
   */
  accessReasonOf(id: SignalId): Reason {
    const cell = this.#vocab.cellOf(this.state.lens, id);
    return !cell || cell.permitted ? null : accessReason(cell.scopes);
  }

  /** The chart's options in a few words, for the closed "Options" row. */
  get optionsSummary(): string {
    const s = this.state;
    const parts: string[] = [];
    if (s.lens === "event") parts.push(windowPhrase(s.event.before, s.event.after));
    if (this.leaveOutApplies) {
      const left = this.#vocab.leaveOuts
        .filter((l) => s.leaveOut[l.id])
        .map((l) => leaveOutPhrase(l.id));
      parts.push(
        left.length > 0
          ? // @wc-include
            `without ${formatList(left)}`
          : // @wc-include
            "all time"
      );
    }
    return formatList(parts, "unit");
  }

  /** Whether the lens groups days: Typical day and Day by day. */
  get groupsDays(): boolean {
    return this.state.lens === "typical_day" || this.state.lens === "daily";
  }

  get dayFilter(): DayFilter | null {
    return this.state.dayFilter;
  }

  /** Why a day condition cannot be used now, or null: exercise, illness and carbs read treatments. */
  dayKindReason(kind: DayKind): Reason {
    const k = this.#vocab.dayKinds.find((x) => x.id === kind);
    if (k && !k.permitted) return accessReason(k.scopes);
    return this.#reason((d) => {
      d.dayFilter = { kind };
    });
  }

  setDayFilter(filter: DayFilter | null): Reason {
    if (filter) {
      const reason = this.dayKindReason(filter.kind);
      if (reason && this.state.dayFilter?.kind !== filter.kind) return reason;
    }
    return this.#commit((d) => {
      d.dayFilter = filter ? { ...filter } : null;
    });
  }

  /** The two groups of days a day condition makes, with their words. */
  get dayFilterGroups(): string[] {
    const f = this.state.dayFilter;
    return f ? [dayFilterText(f, this.clock), "All other days"] : [];
  }

  /** Whether the chart draws nothing yet. */
  get empty(): boolean {
    if (this.eventList) return false;
    return shownSignals(this.state, this.#vocab).length === 0;
  }

  /** What the member does next before the chart can run, or null. */
  get incomplete(): string | null {
    if (this.eventList) return null;
    const shown = shownSignals(this.state, this.#vocab);
    if (this.state.lens === "against" && shown.length === 1) return "Select one more signal.";
    if (shown.length === 0) return "Select a signal.";
    return null;
  }

  /** Whether the lens draws a signal whose dataset can leave time out. */
  get leaveOutApplies(): boolean {
    if (this.state.lens !== "typical_day" && this.state.lens !== "event") return false;
    if (this.eventList) return true;
    return shownSignals(this.state, this.#vocab).some(
      (id) => this.#vocab.cellOf(this.state.lens, id)?.leaveOut
    );
  }

  /** Shown signals that the leave-out options do not narrow. */
  get leaveOutMisses(): SignalId[] {
    if (!this.leaveOutApplies || this.eventList) return [];
    return shownSignals(this.state, this.#vocab).filter(
      (id) => !this.#vocab.cellOf(this.state.lens, id)?.leaveOut
    );
  }

  /** Whether a group of events is rises with no carbs. */
  get hasRises(): boolean {
    return this.state.moments.some((m) => !m.everythingElse && this.#vocab.corroborates(m.what));
  }

  /** Things the spec leaves out or approximates, as notes for the member. */
  get notes(): string[] {
    const notes: string[] = [];
    if (this.state.lens !== "event") return notes;
    for (const m of this.state.moments) {
      if (!m.everythingElse && m.foods && m.foods.length === 0)
        notes.push("Pick a food. Until then, the group shows all meals.");
    }
    return notes;
  }

  /**
   * The moments with their words, whether the engine only approximates them, and where their events
   * land.
   */
  get momentViews(): (Moment & {
    text: string;
    cohorts: CohortRef[];
  })[] {
    const sameAnchor = distinct(this.state.moments.map((m) => m.what)).length === 1;
    return this.state.moments.map((m, i) => ({
      ...m,
      text: momentText(m, !sameAnchor, this.clock, this.glucoseUnits, this.#vocab),
      cohorts: this.cohortsOf(i),
    }));
  }

  /**
   * A group's name in the member's words, with its letter: "A: Meals 06:00 to 08:30". Heads a small
   * chart of the group; the engine's own name for it stays out of view.
   */
  groupHeading(index: number): string {
    const m = this.state.moments[index];
    if (!m) return "";
    return `${GROUP_LETTERS[index]}: ${momentHeading(m, this.clock, this.glucoseUnits, this.#vocab)}`;
  }

  /** The unit the tenant's reports show glucose in: the catalogue's glucose fields carry it. */
  get glucoseUnits(): GlucoseUnits {
    const unit = this.#catalogue.datasets
      .find((d) => d.name === this.#vocab.eventDataset)
      ?.fields.find((f) => f.name === "glucoseP50")?.unit;
    return unit === "mmol/L" ? "mmol" : "mg/dl";
  }

  get glucoseUnit(): string {
    return bgLabel(this.glucoseUnits);
  }

  /**
   * Whether the chart draws more than one group of events: more than one group, or an earlier
   * period beside them. Then each group is drawn in its own hue; one group alone keeps each
   * signal's colour.
   */
  get groupsApart(): boolean {
    if (this.state.lens !== "event" || this.smallMultiples) return false;
    return this.state.moments.length > 1 || this.state.event.comparison !== null;
  }

  /** The schema of one property of an event group, or undefined. */
  #cohortProperty(name: string): Record<string, unknown> | undefined {
    const cohorts: unknown = this.#catalogue.datasets.find(
      (d) => d.name === this.#vocab.eventDataset
    )?.parameters?.properties?.cohorts;
    const items = objectAt(cohorts, "items");
    return objectAt(objectAt(items, "properties"), name);
  }

  /** The lowest and highest value a condition takes, from the schema. */
  conditionLimits(kind: ConditionKind): { min: number; max: number } {
    const props = objectAt(this.#cohortProperty(kind), "properties");
    const min = objectAt(props, "min")?.minimum;
    const max = objectAt(props, "max")?.maximum;
    return {
      min: typeof min === "number" ? min : 0,
      max: typeof max === "number" ? max : 1440,
    };
  }

  /** Whether the engine knows the condition at all. */
  hasCondition(kind: ConditionKind): boolean {
    return this.#cohortProperty(kind) !== undefined;
  }

  /** Why the reader cannot use a condition now, or null. */
  conditionReason(kind: ConditionKind): Reason {
    const scope = this.#cohortProperty(kind)?.["x-scope"];
    if (typeof scope !== "string") return null;
    const holder = this.#catalogue.datasets.find((d) => d.requiredScope === scope);
    const held =
      holder?.permitted ??
      this.#catalogue.datasets.some((d) => d.fields.some((f) => f.scope === scope && f.permitted));
    return held ? null : "Your access cannot read treatments, which this needs.";
  }

  /**
   * The engine's rule for when an event of the kind starts and ends (lows, highs, carbs in a low),
   * or null.
   */
  anchorRule(what: AnchorId): string | null {
    return this.#anchorNotes()[what]?.rule ?? null;
  }

  /** The signals the lens draws, each with the reason it cannot be placed now. */
  get signals(): SignalOption[] {
    const blocked = this.noAccess;
    return this.#vocab.signals
      .filter((s) => this.#vocab.cellOf(this.state.lens, s.id) && !blocked.includes(s.id))
      .map((s) => {
        const placed = this.state.placed.some((p) => p.id === s.id);
        return {
          id: s.id,
          placed,
          reason: placed ? null : this.#reason((d) => this.#place(d, s.id)),
        };
      });
  }

  /** Every signal of the catalogue, whatever the lens, with what the chart can do with it now. */
  get catalogueEntries(): CatalogueEntry[] {
    const lens = this.state.lens;
    const hours = this.rangeHours;
    const most = this.#catalogue.workspace.maxRangeHours;
    const shown = shownSignals(this.state, this.#vocab);
    return this.#vocab.signals.map((s) => {
      const cell = this.#vocab.cellOf(lens, s.id);
      const kept = this.state.placed.some((p) => p.id === s.id);
      // Under `against` a placed signal past the first two is kept for other views but not drawn, so it is not ticked.
      const placed = kept && (lens !== "against" || shown.includes(s.id));
      const drawable = cell !== undefined && cell.permitted;
      const otherLenses = s.lenses.filter(
        (l) => l !== lens && this.#vocab.cellOf(l, s.id)?.permitted === true
      );
      const limit = drawable ? cell.maxRangeHours : s.maxRangeHours;
      const needsShorter = drawable && cell.maxRangeHours < hours;
      let reason: Reason = null;
      if (kept && !placed) reason = againstFull();
      else if (!placed && drawable && !needsShorter)
        reason = this.#reason((d) => this.#place(d, s.id));
      else if (!placed && !drawable && otherLenses.length > 0)
        reason = this.#placeInReason(s.id, otherLenses[0]);
      return {
        id: s.id,
        placed,
        drawable,
        noAccess: !s.permitted,
        accessReason: s.permitted
          ? null
          : accessReason(
              this.#vocab.ws.cells
                .filter((c) => c.signal === s.id)
                .flatMap((c) => c.scopes)
                .filter((scope, i, all) => all.indexOf(scope) === i)
            ),
        upTo: limit < most ? limit : null,
        needsShorter,
        reason,
        otherLenses,
      };
    });
  }

  /**
   * The signals the chart's lens draws, placed or not, whose data does not cover the chart's range,
   * grouped by the longest range each covers, the shortest last.
   */
  get rangeNeeds(): RangeNeed[] {
    const limited = this.catalogueEntries
      .filter((e) => e.needsShorter)
      .map((e) => ({
        id: e.id,
        hours: this.#vocab.cellOf(this.state.lens, e.id)?.maxRangeHours ?? 0,
      }));
    const ranges = this.ranges;
    return limited
      .map((l) => l.hours)
      .filter((h, i, all) => all.indexOf(h) === i)
      .sort((a, b) => b - a)
      .map((hours) => ({
        hours,
        signals: limited.filter((l) => l.hours === hours).map((l) => l.id),
        preset: ranges.filter((r) => r.hours <= hours && r.reason === null).at(-1) ?? null,
      }));
  }

  /** Why switching to `lens` and placing the signal there cannot be done now, or null. */
  #placeInReason(id: SignalId, lens: LensId): Reason {
    return this.#reason((d) => this.#placeIn(d, id, lens));
  }

  /** The spec layer ids a placed signal produced. */
  layersOf(id: SignalId): string[] {
    return this.built.signalLayers[id] ?? [];
  }

  comboLayersOf(key: number): string[] {
    return this.built.comboLayers[key] ?? [];
  }

  /** Where each of a moment's events land: one cohort in each signal's layer. */
  cohortsOf(index: number): CohortRef[] {
    return this.built.momentCohorts[index] ?? [];
  }

  dayGroupLayersOf(index: number): string[] {
    return this.built.dayGroupLayers[index] ?? [];
  }

  /** The spec to run, or null while `incomplete`. */
  toSpec(): Record<string, unknown> | null {
    return this.built.spec;
  }

  /**
   * Applies `change` to a copy and returns why the copy cannot be kept: the change's own refusal,
   * or a limit of the chart or the report.
   */
  #attempt(change: (draft: WorkspaceState) => Reason | void): {
    draft: WorkspaceState;
    reason: Reason;
  } {
    // A server build's snapshot returns the state itself, so the draft is cloned again.
    const draft: WorkspaceState = structuredClone($state.snapshot(this.state));
    const refused = change(draft);
    return { draft, reason: refused || this.#overLimit(draft) };
  }

  #reason(change: (draft: WorkspaceState) => Reason | void): Reason {
    return this.#attempt(change).reason;
  }

  #commit(change: (draft: WorkspaceState) => Reason | void): Reason {
    const { draft, reason } = this.#attempt(change);
    if (!reason) this.state = draft;
    return reason;
  }

  #overLimit(state: WorkspaceState): Reason {
    const built = build(state, this.#context(state));
    const c = this.#catalogue;
    const range = this.#rangeReason(state, this.#hoursOf(state));
    if (range) return range;
    if (built.tracks > c.maxTracks)
      return `A chart has at most ${c.maxTracks} rows. Remove a signal first.`;
    if (built.layers > c.maxLayers)
      return "The chart has too many signals and options to draw. Remove a signal or an option first.";
    if (built.reads.length > c.maxReads)
      return `A report reads at most ${c.maxReads} sets of data.`;
    if (state.moments.length > this.maxMoments)
      return `A chart has at most ${this.maxMoments} groups of events.`;
    if (state.dayGroups.length > MAX_DAY_GROUPS)
      return `A chart has at most ${MAX_DAY_GROUPS} groups of days.`;
    return this.#host.budget(built);
  }

  /** The longest range the shown signals' data covers, and the signal that limits it. */
  #rangeLimit(state: WorkspaceState): { hours: number; by: SignalId | null } {
    let limit: { hours: number; by: SignalId | null } = {
      hours: this.#catalogue.workspace.maxRangeHours,
      by: null,
    };
    // A view of the events one by one draws no signal: only its own dataset limits the range.
    if (state.lens === "event" && state.event.show !== "curve") {
      const hours = this.#catalogue.datasets.find(
        (d) => d.name === this.#vocab.showDataset(state.event.show)
      )?.maxRangeHours;
      return hours !== undefined && hours < limit.hours ? { hours, by: null } : limit;
    }
    for (const id of shownSignals(state, this.#vocab)) {
      const hours = this.#vocab.cellOf(state.lens, id)?.maxRangeHours;
      if (hours !== undefined && hours < limit.hours) limit = { hours, by: id };
    }
    return limit;
  }

  #rangeReason(state: WorkspaceState, hours: number): Reason {
    const limit = this.#rangeLimit(state);
    if (hours <= limit.hours) return null;
    return limit.by
      ? `${signalLabel(limit.by)} shows at most ${wholeDaysText(limit.hours)}. Choose a shorter range first.`
      : `A report covers at most ${wholeDaysText(limit.hours)}.`;
  }

  /** The presets of the chart's own range, each with why it cannot be chosen. */
  get ranges(): RangeOption[] {
    return this.#vocab.rangePresets.map((p) => ({
      ...p,
      label: rangeLabel(p.id),
      reason: this.#reason((d) => {
        d.range = p.hours;
      }),
    }));
  }

  /** Why the chart cannot take the report's range of `hours`, or null. */
  reportRangeReason(hours: number): Reason {
    if (this.state.range !== null) return null;
    return this.#rangeReason(this.state, hours);
  }

  /** Sets the chart's own range; null takes the report's. */
  setRange(hours: number | null): Reason {
    return this.#commit((d) => {
      d.range = hours;
    });
  }

  /** Why the chart cannot take the report's range now, or null. */
  get sameAsReportReason(): Reason {
    return this.#reason((d) => {
      d.range = null;
    });
  }

  #place(d: WorkspaceState, id: SignalId): Reason {
    if (d.placed.some((p) => p.id === id)) return null;
    if (!this.#vocab.cellOf(d.lens, id)) return `${lensLabel(d.lens)} cannot show this signal.`;
    if (d.lens === "against" && shownSignals(d, this.#vocab).length >= 2) return againstFull();
    d.placed.push({ id, marks: {}, relate: {} });
    placeInFamilyLane(d, this.#vocab, id);
    return null;
  }

  /** Places the signal in its family's lane, or removes it. */
  toggleSignal(id: SignalId): Reason {
    return this.#commit((d) => {
      const at = d.placed.findIndex((p) => p.id === id);
      if (at < 0) return this.#place(d, id);
      d.placed.splice(at, 1);
      for (const lane of d.lanes) lane.signals = lane.signals.filter((s) => s !== id);
      d.lanes = d.lanes.filter((l) => l.signals.length > 0);
      d.combos = d.combos.filter((c) => c.a !== id && c.b !== id);
    });
  }

  /** Places the signal in its family's lane; nothing changes when it is on the chart already. */
  placeSignal(id: SignalId): Reason {
    return this.#commit((d) => this.#place(d, id));
  }

  /** Switches to `lens` and places the signal there. */
  placeIn(id: SignalId, lens: LensId): Reason {
    return this.#commit((d) => this.#placeIn(d, id, lens));
  }

  /**
   * The range a switch to `lens` to place the signal gives the chart: the longest preset its data
   * there covers, when the chart's range is longer; else null, and the range stays.
   */
  placeInRange(id: SignalId, lens: LensId): number | null {
    const limit = this.#vocab.cellOf(lens, id)?.maxRangeHours;
    if (limit === undefined || limit >= this.rangeHours) return null;
    return this.#vocab.rangePresets.filter((p) => p.hours <= limit).at(-1)?.hours ?? null;
  }

  #placeIn(d: WorkspaceState, id: SignalId, lens: LensId): Reason {
    const range = this.placeInRange(id, lens);
    this.#toLens(d, lens, false);
    if (range !== null) d.range = range;
    return this.#place(d, id);
  }

  /** Whether the signal can have a lane of its own (spans share one layer). */
  canOwnLane(id: SignalId): boolean {
    return this.state.lens !== "against" && !this.#vocab.cellOf(this.state.lens, id)?.spanKind;
  }

  ownLane(id: SignalId): boolean {
    return this.state.lanes.some((l) => l.own && l.signals.includes(id));
  }

  /** Why the signal cannot move to a lane of its own (or back) now, or null. */
  ownLaneReason(id: SignalId, on: boolean): Reason {
    return this.#reason((d) => this.#setOwnLane(d, id, on));
  }

  setOwnLane(id: SignalId, on: boolean): Reason {
    return this.#commit((d) => this.#setOwnLane(d, id, on));
  }

  #setOwnLane(d: WorkspaceState, id: SignalId, on: boolean): Reason {
    const from = d.lanes.findIndex((l) => l.signals.includes(id));
    if (from < 0) return "Place the signal first.";
    if (d.lanes[from].own === on) return null;
    if (on) {
      d.lanes[from].signals = d.lanes[from].signals.filter((s) => s !== id);
      d.lanes.splice(from + 1, 0, {
        id: `own-${id}`,
        family: this.#vocab.signal(id)?.family ?? "",
        own: true,
        signals: [id],
      });
      d.lanes = d.lanes.filter((l) => l.signals.length > 0);
    } else {
      d.lanes.splice(from, 1);
      placeInFamilyLane(d, this.#vocab, id);
    }
    return null;
  }

  /** The marks the signal can be drawn as under the lens; more than one means the member can choose. */
  marksFor(id: SignalId): { mark: string; label: string; chosen: boolean; reason: Reason }[] {
    const placed = this.state.placed.find((p) => p.id === id);
    const cell = this.#vocab.cellOf(this.state.lens, id);
    if (!cell || !placed) return [];
    const chosen = markOf(placed, this.state.lens, cell)?.mark;
    return markChoices(placed, this.state.lens, cell).map((m) => ({
      mark: m.mark,
      label: markLabel(m.word),
      chosen: m.mark === chosen,
      reason: m.mark === chosen ? null : this.#reason((d) => this.#setMark(d, id, m.mark)),
    }));
  }

  #setMark(d: WorkspaceState, id: SignalId, mark: string): Reason {
    const placed = d.placed.find((p) => p.id === id);
    const cell = this.#vocab.cellOf(d.lens, id);
    if (!placed || !cell) return "Place the signal first.";
    if (!markChoices(placed, d.lens, cell).some((m) => m.mark === mark))
      return "This signal cannot be drawn that way here.";
    placed.marks[d.lens] = mark;
    return null;
  }

  setMark(id: SignalId, mark: string): Reason {
    return this.#commit((d) => this.#setMark(d, id, mark));
  }

  /** The relate options that apply to the signal under the lens. */
  relateOptions(id: SignalId): {
    smooth: number[];
    trend: boolean;
    fromStart: boolean;
  } {
    const cell = this.#vocab.cellOf(this.state.lens, id);
    return {
      smooth: cell?.smooth ?? [],
      trend: cell?.trend ?? false,
      fromStart: (cell?.fromStartMarks ?? []).length > 0,
    };
  }

  relate(id: SignalId): Relate {
    const placed = this.state.placed.find((p) => p.id === id);
    return placed ? relateOf(placed, this.state.lens) : { ...NO_RELATE };
  }

  #setRelate(d: WorkspaceState, id: SignalId, patch: Partial<Relate>): Reason {
    const options = this.relateOptions(id);
    if (patch.smooth != null && !options.smooth.includes(patch.smooth))
      return "This signal cannot be smoothed so here.";
    if (patch.sd != null && !options.smooth.includes(patch.sd))
      return "This signal has no mean and standard deviation here.";
    if (patch.trend && !options.trend) return "This signal has no trend here.";
    if (patch.fromStart && !options.fromStart)
      return "Only glucose around an event can start from zero.";
    const placed = d.placed.find((p) => p.id === id);
    if (!placed) return "Place the signal first.";
    const next = { ...relateOf(placed, d.lens), ...patch };
    if (!next.trend) next.confidence = false;
    placed.relate[d.lens] = next;
    return null;
  }

  /** Why the relate change cannot be made now, or null. */
  relateReason(id: SignalId, patch: Partial<Relate>): Reason {
    return this.#reason((d) => this.#setRelate(d, id, patch));
  }

  setRelate(id: SignalId, patch: Partial<Relate>): Reason {
    return this.#commit((d) => this.#setRelate(d, id, patch));
  }

  /** The placed signals `id` can be combined with, under the lens. */
  partnersOf(id: SignalId): SignalId[] {
    if (this.state.lens === "against" || this.state.lens === "event") return [];
    if (!this.#vocab.cellOf(this.state.lens, id)?.combine) return [];
    return shownSignals(this.state, this.#vocab).filter(
      (other) => other !== id && this.#vocab.cellOf(this.state.lens, other)?.combine
    );
  }

  /** The ops that can combine `a` with `b` at all: subtract needs one unit. */
  opsFor(a: SignalId, b: SignalId): CombineOp[] {
    const unitA = this.#vocab.cellOf(this.state.lens, a)?.unit;
    const unitB = this.#vocab.cellOf(this.state.lens, b)?.unit;
    return unitA === unitB ? ["difference", "ratio"] : ["ratio"];
  }

  #combine(d: WorkspaceState, a: SignalId, b: SignalId, op: CombineOp): Reason {
    const cellA = this.#vocab.cellOf(d.lens, a);
    const cellB = this.#vocab.cellOf(d.lens, b);
    if (!cellA?.combine || !cellB?.combine) return "These signals cannot be combined here.";
    if (op === "difference" && cellA.unit !== cellB.unit)
      return "Subtract takes two signals in one unit.";
    if (d.combos.some((c) => c.lens === d.lens && c.a === a && c.b === b && c.op === op))
      return "The chart already shows this.";
    d.combos.push({ key: freshKey(), lens: d.lens, a, b, op });
    return null;
  }

  combineReason(a: SignalId, b: SignalId, op: CombineOp): Reason {
    return this.#reason((d) => this.#combine(d, a, b, op));
  }

  combine(a: SignalId, b: SignalId, op: CombineOp): Reason {
    return this.#commit((d) => this.#combine(d, a, b, op));
  }

  removeCombo(key: number): Reason {
    return this.#commit((d) => {
      d.combos = d.combos.filter((c) => c.key !== key);
    });
  }

  comboMarkReason(key: number, mark: string): Reason {
    return this.#reason((d) => this.#setComboMark(d, key, mark));
  }

  setComboMark(key: number, mark: string): Reason {
    return this.#commit((d) => this.#setComboMark(d, key, mark));
  }

  #setComboMark(d: WorkspaceState, key: number, mark: string): Reason {
    const combo = d.combos.find((c) => c.key === key);
    if (!combo) return "No such line.";
    if (!this.#vocab.comboMarks(combo.op).includes(mark))
      return "This line cannot be drawn that way.";
    combo.mark = mark;
    return null;
  }

  get findLagReason(): Reason {
    return this.#reason((d) => {
      d.findLag = !d.findLag;
    });
  }

  setFindLag(on: boolean): Reason {
    return this.#commit((d) => {
      d.findLag = on;
    });
  }

  /** Swaps the two signals of `against`, so the other one lies along the axis. */
  swapAgainst(): Reason {
    return this.#commit((d) => {
      const pair = shownSignals(d, this.#vocab);
      if (pair.length < 2) return "Select two signals.";
      const a = d.placed.findIndex((p) => p.id === pair[0]);
      const b = d.placed.findIndex((p) => p.id === pair[1]);
      [d.placed[a], d.placed[b]] = [d.placed[b], d.placed[a]];
    });
  }

  /**
   * Switches the draft's lens. A range of the chart's own that the lens's data cannot cover becomes
   * the longest preset it can; a chart on the report's range keeps it, and the range presets say
   * why it does not fit.
   */
  #switchLens(d: WorkspaceState, id: LensId) {
    d.lens = id;
    if (d.range !== null && this.#rangeReason(d, d.range)) {
      const fits = this.#vocab.rangePresets.filter((p) => !this.#rangeReason(d, p.hours));
      d.range = fits[fits.length - 1]?.hours ?? this.#vocab.rangePresets[0].hours;
    }
  }

  /**
   * Another lens. Placed signals the lens cannot draw stay placed but hidden, so a switch back
   * shows them again.
   */
  setLens(id: LensId): Reason {
    return this.#commit((d) => this.#toLens(d, id));
  }

  /**
   * Why the chart cannot be shown through `id` now, or null: the answer the lens switch shows
   * before it is used.
   */
  lensReason(id: LensId): Reason {
    if (id === this.state.lens) return null;
    return this.#reason((d) => this.#toLens(d, id));
  }

  /**
   * Switches the draft to `id`. When the lens can draw none of the placed signals, it places the
   * nearest equivalents, the first signal of each one's family that the lens draws; with none, the
   * switch is refused, so a chart never turns empty under a question it still names.
   */
  #toLens(d: WorkspaceState, id: LensId, fill = true): Reason {
    const hadShown = shownSignals(d, this.#vocab).length > 0;
    this.#switchLens(d, id);
    if (fill && hadShown && shownSignals(d, this.#vocab).length === 0) {
      const families = d.placed.map((p) => this.#vocab.signal(p.id)?.family);
      for (const family of families.filter((f, i) => families.indexOf(f) === i)) {
        const equivalent = this.#vocab.signals.find(
          (s) => s.family === family && this.#vocab.cellOf(id, s.id)?.permitted
        );
        if (equivalent && (d.lens !== "against" || shownSignals(d, this.#vocab).length < 2))
          this.#place(d, equivalent.id);
      }
      if (shownSignals(d, this.#vocab).length === 0)
        return `${lensLabel(id)} cannot show any signal on this chart. Add a new chart for it.`;
    }
    if (d.range === null && this.#rangeReason(d, this.#hoursOf(d))) {
      const fits = this.#vocab.rangePresets.filter((p) => !this.#rangeReason(d, p.hours));
      d.range = fits[fits.length - 1]?.hours ?? this.#vocab.rangePresets[0].hours;
    }
    return null;
  }

  get addMomentReason(): Reason {
    return this.#reason((d) => this.#addMoment(d, d.moments[0]?.what));
  }

  #addMoment(d: WorkspaceState, what: AnchorId = this.#vocab.firstAnchor): Reason {
    if (d.moments.length >= this.maxMoments)
      return `A chart has at most ${this.maxMoments} groups of events.`;
    if (d.moments.some((m) => m.everythingElse) && d.moments.length >= MAX_OVERLAID_GROUPS)
      return "Remove everything else first. It can go with at most two other groups.";
    const at = d.moments.findIndex((m) => m.everythingElse);
    d.moments.splice(at < 0 ? d.moments.length : at, 0, {
      key: freshKey(),
      what,
    });
    return null;
  }

  addMoment(what: AnchorId = this.#vocab.firstAnchor): Reason {
    return this.#commit((d) => this.#addMoment(d, what));
  }

  /**
   * Whether "everything else" can be offered: a group narrows its events and no group is already
   * everything else.
   */
  get everythingElseApplies(): boolean {
    return elseTarget(this.state.moments, this.#vocab) !== undefined;
  }

  get everythingElseReason(): Reason {
    return this.#reason((d) => this.#addEverythingElse(d));
  }

  #addEverythingElse(d: WorkspaceState): Reason {
    const target = elseTarget(d.moments, this.#vocab);
    if (!target) return "Each kind of event here already has its everything else.";
    if (d.moments.length >= this.maxMoments)
      return `A chart has at most ${this.maxMoments} groups of events.`;
    if (d.moments.length >= MAX_OVERLAID_GROUPS)
      return "Everything else can go with at most two other groups.";
    d.moments.push({ key: freshKey(), what: target, everythingElse: true });
    return null;
  }

  /** Adds the complement of the other moments. */
  addEverythingElse(): Reason {
    return this.#commit((d) => this.#addEverythingElse(d));
  }

  removeMoment(index: number): Reason {
    return this.#commit((d) => {
      if (d.moments.length <= 1) return "A chart around an event has at least one group.";
      d.moments.splice(index, 1);
      if (d.moments.every((m) => m.everythingElse))
        d.moments = [{ key: freshKey(), what: d.moments[0].what }];
      retargetElse(d);
    });
  }

  /** Changes a moment. Meal narrowings are dropped from a moment that is not meals. */
  updateMoment(index: number, patch: MomentPatch): Reason {
    return this.#commit((d) => {
      const moment = d.moments[index];
      if (!moment) return "No such group.";
      if (moment.everythingElse) return "Everything else has no settings of its own.";
      Object.assign(moment, patch);
      for (const key of NARROWINGS)
        if (key in patch && patch[key] === undefined) delete moment[key];
      if (
        (patch.minutesSinceMeal && this.conditionReason("minutesSinceMeal")) ||
        (patch.insulinOnBoard && this.conditionReason("insulinOnBoard"))
      )
        return "Your access cannot read treatments, which this needs.";
      if (!this.#vocab.mealNarrowing(moment.what)) {
        if (patch.grams || patch.foods || patch.foodCategory)
          return "Only meals can be narrowed by size or food.";
        delete moment.grams;
        delete moment.foods;
        delete moment.foodCategory;
      }
      retargetElse(d);
    });
  }

  setDayGroupPreset(preset: DayGroupPresetId): Reason {
    return this.setDayGroups(this.#vocab.dayGroupPreset(preset));
  }

  dayGroupPresetReason(preset: DayGroupPresetId): Reason {
    return this.#reason((d) => {
      d.dayGroups = this.#vocab.dayGroupPreset(preset);
    });
  }

  setDayGroups(groups: Weekday[][]): Reason {
    return this.#commit((d) => {
      if (groups.length === 0 || groups.some((g) => g.length === 0))
        return "Each group has at least one day.";
      if (groups.length > MAX_DAY_GROUPS)
        return `A chart has at most ${MAX_DAY_GROUPS} groups of days.`;
      d.dayGroups = groups.map((g) => [...g]);
    });
  }

  setEvent(patch: Partial<EventOptions>): Reason {
    if (patch.comparison && this.comparisonReason) return this.comparisonReason;
    if (patch.comparison !== undefined) this.comparisonDropped = false;
    return this.#commit((d) => {
      if (patch.before !== undefined && !this.beforeChoices.includes(patch.before))
        return "Choose one of the windows given.";
      if (patch.after !== undefined && !this.afterChoices.includes(patch.after))
        return "Choose one of the windows given.";
      d.event = { ...d.event, ...patch };
    });
  }

  /** Why time of this kind cannot be left out now, or null: the reader's access lacks what it reads. */
  leaveOutReason(id: LeaveOutId): Reason {
    const l = this.#vocab.leaveOuts.find((x) => x.id === id);
    return !l || l.permitted ? null : accessReason(l.scopes);
  }

  setLeaveOut(id: LeaveOutId, on: boolean): Reason {
    const reason = on ? this.leaveOutReason(id) : null;
    if (reason) return reason;
    return this.#commit((d) => {
      d.leaveOut[id] = on;
    });
  }

  setProfileName(name: string | null): Reason {
    return this.#commit((d) => {
      d.profileName = name?.trim() ? name.trim().slice(0, 100) : null;
    });
  }

  /** Replaces the state with a starter's; its range becomes the chart's own when `ownRange`. */
  load(given: Starter, ownRange = true) {
    // A starter held in a component's state is a proxy, which structuredClone refuses.
    const starter = $state.snapshot(given);
    const state = emptyState(this.#vocab, this.#leaveOut);
    state.lens = starter.lens;
    state.range = ownRange ? starter.rangeHours : null;
    for (const s of starter.signals) {
      state.placed.push({
        id: s.id,
        marks: s.mark ? { [starter.lens]: s.mark } : {},
        relate: s.relate ? { [starter.lens]: { ...NO_RELATE, ...s.relate } } : {},
      });
      placeInFamilyLane(state, this.#vocab, s.id);
    }
    if (starter.moments)
      state.moments = starter.moments.map((m) => ({
        ...structuredClone(m),
        key: freshKey(),
      }));
    if (starter.dayGroups) state.dayGroups = starter.dayGroups.map((g) => [...g]);
    if (starter.dayFilter) state.dayFilter = { ...starter.dayFilter };
    state.findLag = starter.findLag ?? false;
    state.event = { ...state.event, ...starter.event };
    this.state = state;
  }

  /**
   * The chart as one sentence, in parts the UI can style. The signals, lens and range read as one
   * clause, laid out by one message; the groups and options follow it as the items of a list.
   */
  caption(): CaptionPart[] {
    const parts = this.#captionParts();
    const inClause = (p: { kind: CaptionKind }) =>
      !this.eventList && (p.kind === "signals" || p.kind === "lens" || p.kind === "range");
    const clause = parts.filter(inClause);
    const listed = parts.filter((p) => !inClause(p));
    const layout =
      clause.length === 0 ? null : clauseLayout(clause.some((p) => p.kind === "signals"));
    const placed: CaptionPart[] = (layout?.slots ?? []).flatMap((slot) => {
      const part = clause.find((p) => p.kind === slot.kind);
      return part ? [{ ...part, before: slot.before }] : [];
    });
    if (layout && placed.length > 0) placed[placed.length - 1].text += layout.after;
    const items = [
      ...(placed.length > 0 ? [placed.map((p) => p.before + p.text).join("")] : []),
      ...listed.map((p) => p.text),
    ];
    const separators = listSeparators(items);
    const first = placed.length > 0 ? 1 : 0;
    return [
      ...placed,
      ...listed.map((p) => {
        const at = first + listed.indexOf(p);
        return { ...p, before: at === 0 ? "" : separators[at - 1] };
      }),
    ];
  }

  #captionParts(): Omit<CaptionPart, "before">[] {
    const s = this.state;
    const parts: Omit<CaptionPart, "before">[] = [];
    if (this.eventList) return this.#eventListCaption();
    if (s.lens === "against") {
      const pair = shownSignals(s, this.#vocab);
      if (pair.length === 2)
        parts.push({
          kind: "signals",
          text: againstText(signalLabel(pair[1]), signalPhrase(pair[0])),
        });
      else if (pair.length === 1) parts.push({ kind: "signals", text: signalLabel(pair[0]) });
      parts.push({
        kind: "lens",
        text: s.findLag
          ? // @wc-include
            "each 15 minutes, with the lag between them"
          : // @wc-include
            "each 15 minutes",
      });
    } else {
      const names = [
        ...this.shown.map((id) => ({ label: signalLabel(id), phrase: signalPhrase(id) })),
        ...this.combos.map((c) => ({ label: comboLabel(c), phrase: comboPhrase(c) })),
      ];
      if (names.length > 0) parts.push({ kind: "signals", text: captionList(names) });
      parts.push({ kind: "lens", text: this.#lensText() });
    }
    parts.push({ kind: "range", text: rangeText(this.rangeHours, this.#vocab.rangePresets) });
    const groups = this.#groupsText();
    if (groups) parts.push({ kind: "groups", text: groups });
    const options = this.#optionsText();
    if (options) parts.push({ kind: "options", text: options });
    return parts;
  }

  /** The caption as one string. */
  captionText(): string {
    return this.caption()
      .map((p) => p.before + p.text)
      .join("");
  }

  /** The caption of a chart of the events one by one. */
  #eventListCaption(): Omit<CaptionPart, "before">[] {
    const s = this.state;
    const anchors = distinct(s.moments.map((m) => m.what));
    const phrase = formatList(anchors.map((a) => anchorPhrase(a)));
    let head: string;
    if (s.event.show === "each") head = againstText(outcomeLabel(this.up), alongPhrase(this.along));
    else if (s.event.show === "spread")
      head = `How many ${phrase} had each ${outcomePhrase(this.figure)}`;
    else {
      const when = whenPhrase(anchors, phrase);
      const axis = whenAxisLabel(s.event.when);
      // @wc-include
      // @wc-context: when-caption
      head = `${when}, ${axis}`;
    }
    const parts: Omit<CaptionPart, "before">[] = [{ kind: "signals", text: head }];
    // The groups are worth naming when one narrows its events, or two share an anchor.
    const narrowed =
      s.moments.some((m) => isNarrowed(m, this.#vocab) || m.everythingElse) ||
      anchors.length < s.moments.length;
    if (narrowed)
      parts.push({
        kind: "groups",
        // @wc-include
        text: `for ${joinAgainst(
          s.moments.map((m) => momentText(m, true, this.clock, this.glucoseUnits, this.#vocab))
        )}`,
      });
    parts.push({ kind: "range", text: rangeText(this.rangeHours, this.#vocab.rangePresets) });
    const options = this.#optionsText();
    if (options) parts.push({ kind: "options", text: options });
    return parts;
  }

  #lensText(): string {
    const s = this.state;
    switch (s.lens) {
      case "timeline":
        // @wc-include
        return "as a timeline";
      case "typical_day":
        // @wc-include
        return "over a typical day";
      case "daily":
        // @wc-include
        return "day by day";
      case "event": {
        const anchors = distinct(s.moments.filter((m) => !m.everythingElse).map((m) => m.what));
        // @wc-include
        const around = `around ${formatList(anchors.map((a) => anchorPhrase(a)))}`;
        const windows = this.#vocab.windows;
        const isDefault =
          s.event.before === windows.defaultBefore && s.event.after === windows.defaultAfter;
        if (isDefault) return around;
        const window = windowPhrase(s.event.before, s.event.after);
        // @wc-include
        // @wc-context: around-window-caption
        return `${around}, ${window}`;
      }
      default:
        return "";
    }
  }

  #groupsText(): string | null {
    const s = this.state;
    if (this.groupsDays && s.dayFilter)
      // @wc-include
      return `${dayFilterPhrase(s.dayFilter, this.clock)} against all other days`;
    if (s.lens === "typical_day") {
      if (s.dayGroups.length === 1 && s.dayGroups[0].length === 7) return null;
      return joinAgainst(s.dayGroups.map((g) => weekdaysText(g, this.#vocab.weekdays)));
    }
    if (s.lens === "event") {
      const sameAnchor = distinct(s.moments.map((m) => m.what)).length === 1;
      if (
        s.moments.length === 1 &&
        !isNarrowed(s.moments[0], this.#vocab) &&
        !s.moments[0].everythingElse
      )
        return null;
      // A group that narrows nothing is named by its events, "all meals", not "all".
      return joinAgainst(
        s.moments.map((m) =>
          momentText(
            m,
            !sameAnchor || (!isNarrowed(m, this.#vocab) && !m.everythingElse),
            this.clock,
            this.glucoseUnits,
            this.#vocab
          )
        )
      );
    }
    return null;
  }

  #optionsText(): string | null {
    const s = this.state;
    const parts: string[] = [];
    if (s.lens === "event") {
      if (s.event.isolatedOnly)
        // @wc-include
        parts.push("only events with nothing else near them");
      if (s.event.requireCorroboration && this.hasRises)
        // @wc-include
        parts.push("only rises the loop answered with extra insulin");
      if (s.event.comparison)
        // @wc-include
        parts.push(`against ${this.dates(s.event.comparison)}`);
    }
    if (this.leaveOutApplies) {
      const left = this.#vocab.leaveOuts
        .filter((l) => s.leaveOut[l.id])
        .map((l) => leaveOutPhrase(l.id));
      if (left.length > 0)
        // @wc-include
        parts.push(`without ${formatList(left)}`);
      if (s.profileName)
        // @wc-include
        parts.push(`only while ${s.profileName} was active`);
    }
    return parts.length > 0 ? formatList(parts, "unit") : null;
  }
}

/**
 * The kind of event an "everything else" group would take: the first kind a group narrows that has
 * no everything else yet (the API takes one for each kind), or undefined.
 */
function elseTarget(moments: Moment[], vocab: Vocabulary): AnchorId | undefined {
  return moments.find(
    (m) => isNarrowed(m, vocab) && !moments.some((o) => o.everythingElse && o.what === m.what)
  )?.what;
}

/**
 * Keeps each "everything else" group on a kind some other group takes: one left without one moves
 * to a kind that has none, else it goes.
 */
function retargetElse(d: WorkspaceState) {
  for (const other of [...d.moments]) {
    if (!other.everythingElse) continue;
    if (d.moments.some((m) => !m.everythingElse && m.what === other.what)) continue;
    const free = d.moments.find(
      (m) => !m.everythingElse && !d.moments.some((o) => o.everythingElse && o.what === m.what)
    );
    if (free) other.what = free.what;
    else d.moments.splice(d.moments.indexOf(other), 1);
  }
}

/** The vocabulary of a catalogue, made once for each catalogue. */
const vocabularies = new WeakMap<CustomReportCatalogue, Vocabulary>();
export function vocabularyOf(catalogue: CustomReportCatalogue): Vocabulary {
  let found = vocabularies.get(catalogue);
  if (!found) vocabularies.set(catalogue, (found = new Vocabulary(catalogue)));
  return found;
}

function placeInFamilyLane(state: WorkspaceState, vocab: Vocabulary, id: SignalId) {
  const family = vocab.laneOf(id);
  const lane = state.lanes.find((l) => l.family === family && !l.own);
  if (lane) {
    if (!lane.signals.includes(id)) lane.signals.push(id);
    return;
  }
  const order = vocab.families;
  const at = state.lanes.findIndex((l) => order.indexOf(l.family) > order.indexOf(family));
  state.lanes.splice(at < 0 ? state.lanes.length : at, 0, {
    id: `lane-${family.toLowerCase()}`,
    family,
    own: false,
    signals: [id],
  });
}

const NARROWINGS = [
  "timeOfDay",
  "weekdays",
  "grams",
  "foods",
  "foodCategory",
  "minutesSinceMeal",
  "startGlucose",
  "insulinOnBoard",
] as const;

/** The object under `key`, or undefined when there is none. */
function objectAt(value: unknown, key: string): Record<string, unknown> | undefined {
  if (!value || typeof value !== "object" || !(key in value)) return undefined;
  const found: unknown = Reflect.get(value, key);
  return found && typeof found === "object" ? Object.fromEntries(Object.entries(found)) : undefined;
}

function distinct<T>(items: T[]): T[] {
  return items.filter((item, i) => items.indexOf(item) === i);
}
