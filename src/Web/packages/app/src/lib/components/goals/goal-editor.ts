import {
  FlagFactGlucose,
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
import { opening, sentBack, type Opened } from "#lib/utils/opened-value.js";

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
  /** What the API says the values measure in glucose; the editor takes a level in the reader's unit. */
  glucose?: FlagFactGlucose;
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
  /** See {@link Opened}: a goal the reader does not change is sent as it was. */
  opened?: Opened;
}

export function measureOfFact(fact: CustomReportFlagFact): GoalMeasure {
  return {
    dataset: fact.dataset,
    field: fact.field.name,
    label: fact.field.label,
    unit: fact.field.unit,
    glucose: fact.glucose,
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
  glucose: FlagFactGlucose | undefined,
  units: GlucoseUnits
): number {
  return entersTenths(glucose, units) ? convertToDisplayUnits(value, units) : value;
}

/** A value the reader entered, in the fact's unit: glucose in mg/dL. */
export function fromDisplayValue(
  value: number,
  glucose: FlagFactGlucose | undefined,
  units: GlucoseUnits
): number {
  return entersTenths(glucose, units) ? convertFromDisplayUnits(value, units) : value;
}

function opened(
  stored: number,
  measure: GoalMeasure,
  units: GlucoseUnits
): Pick<GoalDraft, "value" | "opened"> {
  return opening(stored, toDisplayValue(stored, measure.glucose, units));
}

/** Whether the reader enters the fact's values in mmol/L, which takes one decimal place. */
export function entersTenths(glucose: FlagFactGlucose | undefined, units: GlucoseUnits): boolean {
  return glucose === FlagFactGlucose.Level && units === "mmol";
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
    ...opened(preset.value, measure, units),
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
  const measure = {
    dataset: goal.dataset,
    field: goal.field,
    label: goal.label,
    unit: goal.unit,
    glucose: goal.glucose,
  };
  return {
    measure,
    comparison: goal.comparison,
    ...opened(goal.value, measure, units),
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
  return sentBack(draft.value, draft.opened, (value) =>
    fromDisplayValue(value, draft.measure.glucose, units)
  );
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
