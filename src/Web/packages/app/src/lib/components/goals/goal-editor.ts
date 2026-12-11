import {
  GoalComparison,
  type CustomReportFlagFact,
  type GoalFact,
  type GoalNextStepRequest,
  type GoalPreset,
  type GoalRequest,
  type GoalView,
} from "@nocturne/api-client";
import { convertFromDisplayUnits, convertToDisplayUnits } from "@nocturne/ui/glucose";
import { satisfiesScope } from "#lib/authorization/scopes.js";
import { errorFields } from "#lib/forms/submit-error.js";
import type { GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";

/** The unit the API gives a glucose fact's values in; the editor takes them in the reader's unit. */
const GLUCOSE_UNIT = "mg/dL";

/** The numbers of days the editor offers. */
export const GOAL_DAYS: readonly number[] = [7, 14, 30, 90];

/** The days a goal starts on when the reader picks a fact from the full list. */
const DEFAULT_DAYS = 14;

/** The fact a goal is written on, as the facts list or the goal it follows names it. */
export interface GoalMeasure {
  dataset: string;
  field: string;
  label: string;
  /** The fact's own unit, mg/dL for glucose. */
  unit?: string;
}

/** A goal as the editor holds it: its value in the unit the reader reads the fact in. */
export interface GoalDraft {
  measure: GoalMeasure;
  comparison: GoalComparison;
  /** Null until the reader gives one. */
  value: number | null;
  days: number;
  /** A date as a date field holds it (YYYY-MM-DD), or empty for none. */
  dueOn: string;
  /** The goal this one is the next step of. */
  followsId?: string;
  /**
   * The value the draft opened with, where the reader's unit cannot hold it exactly: as the API
   * stores it, and as the field shows it. While the field still holds `shown`, the draft's value is
   * `stored`, so a goal the reader does not change is sent as it was.
   */
  opened?: { stored: number; shown: number };
}

export function measureOfFact(fact: CustomReportFlagFact): GoalMeasure {
  return {
    dataset: fact.dataset,
    field: fact.field.name,
    label: fact.field.label,
    unit: fact.field.unit,
  };
}

export function findGoalFact(
  facts: GoalFact[],
  dataset: string,
  field: string
): GoalFact | undefined {
  return facts.find(({ fact }) => fact.dataset === dataset && fact.field.name === field);
}

/**
 * A value in the fact's unit as the reader enters it: glucose for a reader in mmol/L is converted,
 * to one decimal place. Any other value, a glucose value in mg/dL too, is the API's own number.
 */
export function toDisplayValue(
  value: number,
  unit: string | undefined,
  units: GlucoseUnits
): number {
  return entersTenths(unit, units) ? convertToDisplayUnits(value, units) : value;
}

/** A value the reader entered, in the fact's unit: glucose in mg/dL. */
export function fromDisplayValue(
  value: number,
  unit: string | undefined,
  units: GlucoseUnits
): number {
  return entersTenths(unit, units) ? convertFromDisplayUnits(value, units) : value;
}

/**
 * A stored value as a draft opens with it: what the field shows, and the stored value where the two
 * differ.
 */
function opening(
  stored: number,
  unit: string | undefined,
  units: GlucoseUnits
): Pick<GoalDraft, "value" | "opened"> {
  const shown = toDisplayValue(stored, unit, units);
  return shown === stored ? { value: shown } : { value: shown, opened: { stored, shown } };
}

/** Whether the reader enters the fact's values in mmol/L, which takes one decimal place. */
export function entersTenths(unit: string | undefined, units: GlucoseUnits): boolean {
  return unit === GLUCOSE_UNIT && units === "mmol";
}

export function draftOfPreset(
  preset: GoalPreset,
  fact: CustomReportFlagFact,
  units: GlucoseUnits
): GoalDraft {
  const measure = measureOfFact(fact);
  return {
    measure,
    comparison: preset.comparison,
    ...opening(preset.value, measure.unit, units),
    days: preset.days,
    dueOn: "",
  };
}

/** A new draft for a fact picked from the full list. The reader gives the comparison and the value. */
export function draftOfFact(fact: CustomReportFlagFact): GoalDraft {
  return {
    measure: measureOfFact(fact),
    comparison: GoalComparison.AtLeast,
    value: null,
    days: DEFAULT_DAYS,
    dueOn: "",
  };
}

/** The next step of a goal: the same fact, starting from the goal's own terms, with no due date. */
export function draftOfNextStep(goal: GoalView, units: GlucoseUnits): GoalDraft {
  return {
    measure: { dataset: goal.dataset, field: goal.field, label: goal.label, unit: goal.unit },
    comparison: goal.comparison,
    ...opening(goal.value, goal.unit, units),
    days: goal.days,
    dueOn: "",
    followsId: goal.id,
  };
}

/**
 * The numbers of days the editor offers for a draft: its own number too when a goal it follows has
 * another.
 */
export function dayChoices(days: number): number[] {
  return GOAL_DAYS.includes(days) ? [...GOAL_DAYS] : [...GOAL_DAYS, days].sort((a, b) => a - b);
}

/**
 * Whether the draft has every term a goal needs. Whether the fact takes the value is the API's
 * check.
 */
export function isComplete(draft: GoalDraft): draft is GoalDraft & { value: number } {
  return draft.value != null && Number.isFinite(draft.value);
}

/**
 * The draft's value in the fact's unit, as the API stores it; null until the reader gives one. A
 * value the reader has not changed is the one the draft opened with (`GoalDraft.opened`), not that
 * value converted there and back.
 */
export function storedValue(draft: GoalDraft, units: GlucoseUnits): number | null {
  return isComplete(draft) ? sentValue(draft, units) : null;
}

function sentValue(draft: GoalDraft & { value: number }, units: GlucoseUnits): number {
  if (draft.opened && draft.value === draft.opened.shown) return draft.opened.stored;
  return fromDisplayValue(draft.value, draft.measure.unit, units);
}

/** The terms the API takes for a draft: the value in the fact's unit. */
export function termsOf(
  draft: GoalDraft & { value: number },
  units: GlucoseUnits
): GoalNextStepRequest {
  return {
    days: draft.days,
    comparison: draft.comparison,
    value: sentValue(draft, units),
    dueOn: draft.dueOn || undefined,
  };
}

/** The body the API takes for a draft that follows no goal. */
export function requestOf(draft: GoalDraft & { value: number }, units: GlucoseUnits): GoalRequest {
  return { dataset: draft.measure.dataset, field: draft.measure.field, ...termsOf(draft, units) };
}

/**
 * The first scope the fact needs that the reader does not hold, or null when the reader may check
 * the fact. A fact the API does not permit names a scope even when the reader's scopes do not show
 * which.
 */
export function missingScopeOf(
  fact: CustomReportFlagFact,
  granted: readonly string[]
): string | null {
  if (fact.field.permitted) return null;
  return fact.scopes.find((scope) => !satisfiesScope(granted, scope)) ?? fact.scopes[0] ?? "";
}

/** The API's messages for a refused goal, at the part of the form each belongs to. */
export interface GoalFieldErrors {
  measure: string[];
  comparison: string[];
  value: string[];
  days: string[];
  dueOn: string[];
  /** Messages for a field the form does not show. */
  other: string[];
}

const FORM_FIELDS: Record<string, Exclude<keyof GoalFieldErrors, "other">> = {
  dataset: "measure",
  field: "measure",
  comparison: "comparison",
  value: "value",
  days: "days",
  dueon: "dueOn",
};

/**
 * The messages a refused write carries for each field, or null when it carries none. The API names
 * a field in its own case, and a body that failed to bind as a path (`$.value`).
 */
export function fieldErrorsOf(err: unknown): GoalFieldErrors | null {
  const fields = errorFields(err);
  if (!fields) return null;

  const errors: GoalFieldErrors = {
    measure: [],
    comparison: [],
    value: [],
    days: [],
    dueOn: [],
    other: [],
  };
  for (const [key, messages] of Object.entries(fields)) {
    const name = key.slice(key.lastIndexOf(".") + 1).toLowerCase();
    errors[FORM_FIELDS[name] ?? "other"].push(...messages);
  }
  return errors;
}
