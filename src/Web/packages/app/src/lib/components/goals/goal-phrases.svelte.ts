import {
  FlagFactGlucose,
  GoalComparison,
  GoalEventKind,
  GoalOutcome,
  GoalState,
  GoalUncheckableReason,
  type GoalProgress,
  type GoalRecordEntry,
  type GoalView,
} from "@nocturne/api-client";
import type { PinHead } from "@nocturne/charts/core";
import { formatCalendarDate } from "#lib/components/calendar/calendar-date.js";
import { scopeLabels } from "#lib/constants/scope-labels.svelte.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import {
  bg,
  bgLabel,
  bgRange,
  bgText,
  formatLocale,
  formatMediumDate,
  percentFigure,
  typedPercent,
} from "#lib/utils/formatting.js";
import { plural } from "#lib/utils/plural.js";

/**
 * Whether the API says the goal's values are glucose levels, which the page shows in the reader's
 * unit.
 */
const isGlucose = (goal: Partial<Pick<GoalView, "glucose">>) =>
  goal.glucose === FlagFactGlucose.Level;

/** The places the app writes glucose at in the reader's unit: one in mmol/L, none in mg/dL. */
const glucosePlaces = () => (glucoseUnits.current === "mmol" ? 1 : 0);

/** The decimal places a number is given to. */
function placesOf(value: number): number {
  const text = String(value);
  if (text.includes("e")) return 0;
  const point = text.indexOf(".");
  return point < 0 ? 0 : text.length - point - 1;
}

function written(value: number, places: number): string {
  return value.toLocaleString(formatLocale(), {
    minimumFractionDigits: places,
    maximumFractionDigits: places,
  });
}

/** The goal's terms: its fact's unit and its value. */
type FiguredGoal = Partial<Pick<GoalView, "unit" | "glucose">> & Pick<GoalView, "value">;

/**
 * A value of the goal's fact as a number. A glucose value is written as the app writes glucose
 * everywhere, so a goal reads the same in the strip, the record and the chart. Any other value is
 * written at the places the API gives it, which keeps a figure of 69.6% from reading as a goal of
 * 70%.
 */
function valueNumber(goal: FiguredGoal, value: number): string {
  return isGlucose(goal) ? bgText(value) : written(value, placesOf(value));
}

/** The unit as the page writes it after a number. */
function unitWords(goal: Partial<Pick<GoalView, "unit" | "glucose">>): string {
  return isGlucose(goal) ? bgLabel() : (goal.unit ?? "");
}

/**
 * A value of the goal's fact with its unit, in the reader's glucose unit, at the places the API
 * gives it.
 */
export function measureValue(goal: FiguredGoal, value: number): string {
  if (goal.unit === "%") return typedPercent(value);
  const number = valueNumber(goal, value);
  const unit = unitWords(goal);
  return unit ? `${number} ${unit}` : number;
}

/** The value and its unit apart, for a figure set large beside a small unit. */
export function figureParts(goal: FiguredGoal, value: number): { value: string; unit: string } {
  if (goal.unit === "%") {
    const { text, sign } = percentFigure(value, "typed");
    return { value: text, unit: sign };
  }
  return { value: valueNumber(goal, value), unit: unitWords(goal) };
}

/**
 * A goal's due date in words. It is a calendar date with no time or zone, so it is written from its
 * own year, month and day: a date read as an instant shows the day before to a reader west of UTC.
 */
export function dueDate(dueOn: string): string {
  return formatCalendarDate(dueOn.slice(0, 10), formatLocale(), {
    year: "numeric",
    month: "short",
    day: "numeric",
  });
}

type RuledGoal = FiguredGoal & Pick<GoalView, "comparison" | "dueOn">;

/** The goal as a rule: "At least 60% by 1 Mar 2027". */
export function goalRule(goal: RuledGoal): string {
  const value = measureValue(goal, goal.value);
  const rule =
    goal.comparison === GoalComparison.AtLeast ? `At least ${value}` : `At most ${value}`;
  return goal.dueOn ? `${rule} by ${dueDate(goal.dueOn)}` : rule;
}

/**
 * The fact's name with the glucose it counts, in the reader's unit: "Time in consensus range,
 * 70-180 mg/dL" or "Time below consensus range, under 70 mg/dL". An own range that changes during
 * the day is given by its widest limits, and the name says so.
 */
export function measureName(goal: Pick<GoalView, "label" | "range">): string {
  const { label, range } = goal;
  const varies = range?.variesOverDay ?? false;
  const low = range?.low;
  const high = range?.high;
  if (low != null && high != null) {
    const limits = bgRange(low, high);
    return varies ? `${label}, ${limits} at the widest limits` : `${label}, ${limits}`;
  }
  if (high != null) {
    const limit = `${bgText(high)} ${bgLabel()}`;
    return varies ? `${label}, under ${limit} at the widest limits` : `${label}, under ${limit}`;
  }
  if (low != null) {
    const limit = `${bgText(low)} ${bgLabel()}`;
    return varies ? `${label}, over ${limit} at the widest limits` : `${label}, over ${limit}`;
  }
  return label;
}

interface Amount {
  size: string;
  /** The amount is smaller than `size`, which is the least the app's glucose places hold. */
  lessThan: boolean;
}

/**
 * A distance or a change, above zero, in the reader's unit: points for a percent, at the places the
 * API gives it. A glucose amount is written at the app's glucose places; one too small to show
 * there is less than the least amount those places hold, so an amount the API gives is never
 * written as zero.
 */
function amount(goal: Partial<Pick<GoalView, "unit" | "glucose">>, size: number): Amount {
  if (goal.unit === "%") return { size: plural(size, ["# point", "# points"]), lessThan: false };
  if (isGlucose(goal)) {
    const places = glucosePlaces();
    const shown = bg(size);
    return shown === 0
      ? { size: `${written(10 ** -places, places)} ${bgLabel()}`, lessThan: true }
      : { size: `${bgText(size)} ${bgLabel()}`, lessThan: false };
  }
  const number = written(size, placesOf(size));
  const unit = unitWords(goal);
  return { size: unit ? `${number} ${unit}` : number, lessThan: false };
}

function distanceLine(goal: GoalView, distance: number): string {
  const { size, lessThan } = amount(goal, Math.abs(distance));
  if (distance < 0)
    return lessThan ? `Less than ${size} below the goal.` : `${size} below the goal.`;
  return lessThan ? `Less than ${size} above the goal.` : `${size} above the goal.`;
}

/**
 * Where the figure stands against the goal, as the API judged it. Empty when there is nothing to
 * state. A goal the API says is overdue says so first: "Due 1 Mar 2027. Not met."
 */
export function standing(goal: GoalView): string {
  const progress = goal.progress;
  if (!progress) return "";
  const overdue = goal.overdue && goal.dueOn ? `Due ${dueDate(goal.dueOn)}. ` : "";
  switch (progress.outcome) {
    case GoalOutcome.Met:
      return `${overdue}Met.`;
    case GoalOutcome.NoData:
      return `${overdue}${plural(goal.days, ["No data in the last # day.", "No data in the last # days."])}`;
    case GoalOutcome.TooLittleData:
      if (progress.coverage == null)
        return `${overdue}${plural(goal.days, ["Too little data in the last # day.", "Too little data in the last # days."])}`;
      return `${overdue}Too little data. The sensor data covers ${typedPercent(progress.coverage)} of the last ${plural(goal.days, ["# day", "# days"])}.`;
    default: {
      const notMet = overdue ? `${overdue}Not met.` : "";
      if (progress.distance == null || progress.distance === 0) return notMet || "Not met.";
      const distance = distanceLine(goal, progress.distance);
      return notMet ? `${notMet} ${distance}` : distance;
    }
  }
}

/**
 * The change from the previous period, or why there is none to state. Empty when the goal has no
 * figure.
 */
export function changeLine(goal: GoalView): string {
  const progress = goal.progress;
  if (!progress || progress.value == null) return "";
  if (
    progress.previousOutcome === GoalOutcome.TooLittleData ||
    progress.previousOutcome === GoalOutcome.NoData
  )
    return plural(goal.days, [
      "The previous # day had too little data to compare.",
      "The previous # days had too little data to compare.",
    ]);
  const change = progress.change;
  if (change == null) return "";
  if (change === 0)
    return plural(goal.days, [
      "No change from the previous # day.",
      "No change from the previous # days.",
    ]);
  const { size, lessThan } = amount(goal, Math.abs(change));
  const period = plural(goal.days, ["# day", "# days"]);
  if (change > 0)
    return lessThan
      ? `Up less than ${size} from the previous ${period}.`
      : `Up ${size} from the previous ${period}.`;
  return lessThan
    ? `Down less than ${size} from the previous ${period}.`
    : `Down ${size} from the previous ${period}.`;
}

/** The window a goal is judged over: "last 14 days", and "last 24 hours" for one day. */
export function goalWindow(days: number): string {
  return days === 1
    ? plural(24, ["last # hour", "last # hours"])
    : plural(days, ["last # day", "last # days"]);
}

/**
 * The heading of a goal's chart: "Last 14 days, each week", and "Last 24 hours, each week" for one
 * day.
 */
export function trajectoryWindow(days: number): string {
  // eslint-disable-next-line count/no-count-guard -- one day is worded "last 24 hours", not counted
  return days === 1
    ? "Last 24 hours, each week"
    : plural(days, ["Last # day, each week", "Last # days, each week"]);
}

/** The goal's terms on one line: "At least 70%, last 14 days, by Mar 1, 2027". */
export function termsLine(goal: RuledGoal & Pick<GoalView, "days">): string {
  const rule = goalRule({ ...goal, dueOn: undefined });
  const terms = `${rule}, ${goalWindow(goal.days)}`;
  return goal.dueOn ? `${terms}, by ${dueDate(goal.dueOn)}` : terms;
}

/**
 * Where the figure stands, in a few words: "Met", "6 points below", "Too little data, 41% covered".
 * Null when there is nothing to state. The judgement is the API's.
 */
function standingShort(goal: GoalView): string | null {
  const progress = goal.progress;
  if (!progress) return null;
  switch (progress.outcome) {
    case GoalOutcome.Met:
      return "Met";
    case GoalOutcome.NoData:
      return "No data";
    case GoalOutcome.TooLittleData:
      return progress.coverage == null
        ? "Too little data"
        : `Too little data, ${typedPercent(progress.coverage)} covered`;
    default: {
      if (progress.distance == null || progress.distance === 0) return "Not met";
      const { size, lessThan } = amount(goal, Math.abs(progress.distance));
      if (progress.distance < 0)
        return lessThan ? `Not met, less than ${size} below` : `Not met, ${size} below`;
      return lessThan ? `Not met, less than ${size} above` : `Not met, ${size} above`;
    }
  }
}

/** The change from the previous period in a few words: "Up 4 points", "No change"; null for none. */
function changeShort(goal: GoalView): string | null {
  const progress = goal.progress;
  if (!progress || progress.value == null) return null;
  const change = progress.change;
  if (change == null) return null;
  if (change === 0) return "No change";
  const { size, lessThan } = amount(goal, Math.abs(change));
  if (change > 0) return lessThan ? `Up less than ${size}` : `Up ${size}`;
  return lessThan ? `Down less than ${size}` : `Down ${size}`;
}

/**
 * A goal's status on one line, for a summary: why there is no progress, or whether it is met and
 * how it moved. "Overdue" leads for a goal the API says is past its due date.
 */
export function statusLine(goal: GoalView): string {
  const unchecked = uncheckableLine(goal);
  if (unchecked) return unchecked;
  const parts = [goal.overdue ? "Overdue" : null, standingShort(goal), changeShort(goal)];
  return parts.filter((part): part is string => !!part).join(" · ");
}

/**
 * The change line's whole sentence, for a screen reader and a tooltip: the compact `statusLine`
 * leaves out the period it compares with.
 */
export function statusDetail(goal: GoalView): string {
  const unchecked = uncheckableLine(goal);
  if (unchecked) return unchecked;
  return [standing(goal), changeLine(goal)].filter(Boolean).join(" ");
}

/** The quiet statement of when the goal was first reached, if it was. */
export function reachedLine(goal: Pick<GoalView, "reachedAt">): string | null {
  return goal.reachedAt ? `Reached ${formatMediumDate(goal.reachedAt)}.` : null;
}

/** Why the reader gets no progress for the goal, or null when they do. */
export function uncheckableLine(
  goal: Pick<GoalView, "uncheckable" | "missingScope">
): string | null {
  switch (goal.uncheckable) {
    case GoalUncheckableReason.HistoryLimited:
      return "24 hours only. Progress over a period is not available.";
    case GoalUncheckableReason.MissingScope: {
      const labels: Record<string, string> = scopeLabels();
      const scope = goal.missingScope ? labels[goal.missingScope] : undefined;
      return scope
        ? `Your access does not include "${scope}". Progress is not available.`
        : "Your access does not include this data. Progress is not available.";
    }
    case GoalUncheckableReason.UnknownFact:
      return "Nocturne cannot measure this goal. Progress is not available.";
    default:
      return null;
  }
}

/**
 * What a pin draws: a goal's terms and scale, and the figure it stands on. A goal that is not saved
 * has a figure without a judgement, and no id.
 */
export type PinnedGoal = Pick<
  GoalView,
  "unit" | "comparison" | "value" | "dueOn" | "state" | "scaleMax" | "color"
> &
  Partial<Pick<GoalView, "glucose" | "id">> & {
    progress?: Partial<Pick<GoalProgress, "value" | "outcome" | "met">>;
  };

/**
 * Whether the page states a met or not met judgement for the goal: only for a goal in force with a
 * judged figure.
 */
export function isJudged(goal: Pick<PinnedGoal, "state" | "progress">): boolean {
  const outcome = goal.progress?.outcome;
  return (
    goal.state === GoalState.Active &&
    (outcome === GoalOutcome.Met || outcome === GoalOutcome.NotMet)
  );
}

/** A goal's pin head: filled when met, hollow when not met, dashed where the page states neither. */
export function pinHead(goal: Pick<PinnedGoal, "state" | "progress">): PinHead {
  if (!isJudged(goal)) return "dashed";
  return goal.progress?.met ? "filled" : "hollow";
}

/** A member as a line names them: the reader as "You". */
function memberName(
  member: { subjectId?: string; name?: string } | undefined,
  viewerId: string | undefined
): string {
  if (member?.subjectId && member.subjectId === viewerId) return "You";
  return member?.name ?? "A person whose account was deleted";
}

/**
 * One line of a goal's record, with the goal's rule, since a record can hold the steps before the
 * goal too. `viewerId` is the reader's own subject, who is written as "You".
 */
export function recordLine(
  goal: RuledGoal,
  entry: GoalRecordEntry,
  viewerId: string | undefined
): string {
  if (entry.kind === GoalEventKind.Reached)
    return `Reached a goal: ${goalRule({ ...goal, dueOn: undefined })}.`;
  const rule = goalRule(goal);
  const who = memberName(entry, viewerId);
  switch (entry.kind) {
    case GoalEventKind.Set:
      return `${who} set a goal: ${rule}.`;
    case GoalEventKind.Proposed:
      return `${who} proposed a goal: ${rule}.`;
    case GoalEventKind.Agreed:
      return `${who} agreed to a goal: ${rule}.`;
    case GoalEventKind.Declined:
      return `${who} declined a goal: ${rule}.`;
    case GoalEventKind.Retired:
      return `${who} retired a goal: ${rule}.`;
    default:
      return `${who} set a next step after a goal: ${rule}.`;
  }
}

/**
 * The terms of the goal a next step follows, in brackets after a sentence's words for that goal: "
 * (At most 36%)". Empty where the goal's steps do not hold the goal it follows.
 */
function followedTerms(
  goal: Pick<GoalView, "previousGoalId" | "steps" | "unit"> & Partial<Pick<GoalView, "glucose">>
): string {
  const followed = goal.steps.find((step) => step.goalId === goal.previousGoalId);
  return followed
    ? ` (${goalRule({ unit: goal.unit, glucose: goal.glucose, comparison: followed.comparison, value: followed.value, dueOn: undefined })})`
    : "";
}

/**
 * A proposal that waits for an owner: who proposed a goal for which fact, the goal's terms, and
 * when. A proposal that is the next step of a goal says so, with the terms of the goal it follows:
 * accepting it ends that goal.
 */
export function proposalLine(goal: GoalView, viewerId: string | undefined): string {
  const proposed = goal.record.find((entry) => entry.kind === GoalEventKind.Proposed);
  const who = memberName(goal.proposedBy ?? proposed, viewerId);
  const on = formatMediumDate(proposed?.at ?? goal.createdAt);
  const terms = `${goalRule(goal)}, for the last ${plural(goal.days, ["# day", "# days"])}. Proposed ${on}.`;
  return goal.previousGoalId
    ? `${who} proposed the next step of the goal for ${measureName(goal)}${followedTerms(goal)}. Next step: ${terms}`
    : `${who} proposed a goal for ${measureName(goal)}. Goal: ${terms}`;
}

/** What accepting a next step does to the goal it follows, for the confirmation an owner gets. */
export function acceptStepLine(
  goal: Pick<GoalView, "previousGoalId" | "steps" | "unit"> & Partial<Pick<GoalView, "glucose">>
): string {
  return `The goal in force${followedTerms(goal)} moves to Past goals. Its record stays.`;
}

/**
 * What an owner's next step does to the goal it follows: the sentence `acceptStepLine` gives for a
 * proposal.
 */
export function setStepLine(
  follows: Pick<GoalView, "unit" | "comparison" | "value"> & Partial<Pick<GoalView, "glucose">>
): string {
  const terms = goalRule({
    unit: follows.unit,
    glucose: follows.glucose,
    comparison: follows.comparison,
    value: follows.value,
    dueOn: undefined,
  });
  return `The goal in force (${terms}) moves to Past goals. Its record stays.`;
}

/** How a goal that is no longer in force ended. */
export function endedLine(goal: Pick<GoalView, "state" | "endedAt">): string {
  const on = goal.endedAt ? ` ${formatMediumDate(goal.endedAt)}` : "";
  switch (goal.state) {
    case GoalState.Reached:
      return `Reached and replaced${on}.`;
    case GoalState.Retired:
      return `Retired${on}.`;
    case GoalState.Declined:
      return `Declined${on}.`;
    default:
      return `Replaced${on}.`;
  }
}

/**
 * Who declined a proposal and when, as its record says; when alone where the record has no such
 * entry.
 */
export function declinedLine(
  goal: Pick<GoalView, "record" | "state" | "endedAt">,
  viewerId: string | undefined
): string {
  const declined = goal.record.find((entry) => entry.kind === GoalEventKind.Declined);
  if (!declined) return endedLine(goal);
  return `${memberName(declined, viewerId)} declined it ${formatMediumDate(declined.at)}.`;
}

/** What a screen reader says for the bar and its pin. */
export function pinLabel(goal: PinnedGoal): string {
  const rule = goalRule(goal);
  if (goal.state === GoalState.Proposed) return `Goal: ${rule}. Proposed. Not in force.`;
  const value = goal.progress?.value;
  if (value == null) return `Goal: ${rule}.`;
  const figure = measureValue(goal, value);
  if (!isJudged(goal)) return `${figure}. Goal: ${rule}.`;
  return `${figure}. Goal: ${rule}. ${goal.progress?.met ? "Met" : "Not met"}.`;
}

/**
 * The unit a reader enters and reads a fact's values in: the reader's glucose unit, or the fact's
 * own.
 */
export function unitLabel(goal: Partial<Pick<GoalView, "unit" | "glucose">>): string {
  return isGlucose(goal) ? bgLabel() : (goal.unit ?? "");
}
