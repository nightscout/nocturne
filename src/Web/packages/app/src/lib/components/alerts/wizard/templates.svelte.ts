import {
  AlertPresetGroup,
  AlertRuleSeverity,
  TrackerMode,
  type AlertPresetResponse,
  type TrackerCategory,
  type TrackerDefinitionDto,
} from "@nocturne/api-client";
import { bgLabel, time, bgText, typedPercent } from "#lib/utils/formatting.js";
import { daysText, hoursText, minutesText } from "#lib/utils/count-phrases.svelte.js";
import { ratePerMinuteText, summarizeCondition } from "../summarizeCondition.svelte";
import {
  browserTimeZone,
  defaultPayload,
  ensureCompositeRoot,
  nodeFromApi,
  type ConditionNode,
  type RateOfChangeCondition,
} from "../types";

/**
 * The alert types the wizard has a name and a description for. The API's presets say which of them
 * there are, in what order and with what condition; `custom` is the wizard's own and hands the
 * whole condition to the rule builder.
 */
export const TEMPLATE_IDS = [
  "urgent_low",
  "low",
  "high",
  "falling_fast",
  "rising_fast",
  "no_readings",
  "urgent_low_soon",
  "reservoir_low",
  "pump_battery_low",
  "battery_change_due",
  "site_change_due",
  "sensor_change_due",
  "loop_not_running",
  "phone_battery_low",
  "custom",
] as const;

export type TemplateId = (typeof TEMPLATE_IDS)[number];

export interface TemplateDef {
  id: TemplateId;
  /** `common` types are listed first; `more` sit behind a disclosure. */
  group: "common" | "more";
  severity: AlertRuleSeverity;
  /** Whether "wait before alerting" applies; a type with its own duration has none. */
  canWait: boolean;
  /** Whether the alert closes at once when the opposite of its condition is true. */
  autoResolve: boolean;
  /**
   * The tracker categories that measure the age this type alerts on. With a tracker of one of them
   * the type reads that tracker; `build` is what it reads with none.
   */
  trackerCategories?: readonly TrackerCategory[];
  /**
   * The age, in hours, the type alerts at on a tracker with no lifespan. Set on a type that reads
   * nothing without a tracker, and so is offered only when there is one.
   */
  trackerOnlyAgeHours?: number;
  build: () => ConditionNode | null;
}

const CUSTOM: TemplateDef = {
  id: "custom",
  group: "more",
  severity: AlertRuleSeverity.Warning,
  canWait: false,
  autoResolve: false,
  build: () => null,
};

/** The types to choose from: each preset this build has copy for, then `custom`. */
export function templatesFrom(presets: readonly AlertPresetResponse[]): TemplateDef[] {
  const known = presets.flatMap((preset): TemplateDef[] => {
    const id = TEMPLATE_IDS.find((t) => t === preset.id);
    if (!id || id === "custom") return [];
    const kind = preset.conditionType;
    const params: unknown = preset.conditionParams;
    return [
      {
        id,
        group: preset.group === AlertPresetGroup.Common ? "common" : "more",
        severity: preset.severity ?? AlertRuleSeverity.Warning,
        canWait: preset.canWait ?? false,
        autoResolve: preset.autoResolve ?? false,
        trackerCategories: preset.trackerCategories?.length ? preset.trackerCategories : undefined,
        trackerOnlyAgeHours: preset.trackerOnlyAgeHours ?? undefined,
        build: () => nodeFromApi(kind, structuredClone(params)),
      },
    ];
  });
  return [...known, CUSTOM];
}

/** Built per call so wuchale reads them in the current locale. */
export function templateLabel(id: TemplateId): string {
  switch (id) {
    case "urgent_low":
      return "Urgent low";
    case "low":
      return "Low";
    case "high":
      return "High";
    case "falling_fast":
      return "Falling fast";
    case "rising_fast":
      return "Rising fast";
    case "no_readings":
      return "No readings";
    case "urgent_low_soon":
      return "Urgent low soon";
    case "reservoir_low":
      return "Pump reservoir low";
    case "pump_battery_low":
      return "Pump battery low";
    case "battery_change_due":
      return "Battery change due";
    case "site_change_due":
      return "Site change due";
    case "sensor_change_due":
      return "Sensor change due";
    case "loop_not_running":
      return "Loop not running";
    case "phone_battery_low":
      return "Phone battery low";
    case "custom":
      return "Build your own";
  }
}

export function templateDescription(id: TemplateId): string {
  switch (id) {
    case "urgent_low":
      return "Glucose is below a level that needs action now.";
    case "low":
      return "Glucose is below the level you set.";
    case "high":
      return "Glucose is above the level you set.";
    case "falling_fast":
      return "Glucose decreases faster than the rate you set.";
    case "rising_fast":
      return "Glucose increases faster than the rate you set.";
    case "no_readings":
      return "The sensor sends no glucose readings.";
    case "urgent_low_soon":
      return "The forecast shows an urgent low in the next minutes.";
    case "reservoir_low":
      return "The pump has little insulin left.";
    case "pump_battery_low":
      return "The pump battery is almost empty.";
    case "battery_change_due":
      return "The battery is older than the age you set.";
    case "site_change_due":
      return "The infusion site is older than the age you set.";
    case "sensor_change_due":
      return "The sensor is older than the age you set.";
    case "loop_not_running":
      return "The loop has not run for some time.";
    case "phone_battery_low":
      return "The battery of the phone that uploads the data is almost empty.";
    case "custom":
      return "Combine conditions with the rule builder.";
  }
}

/** What the person has chosen so far, before it becomes a rule. */
export interface AlertDraft {
  template: TemplateId;
  /** The type the draft was started from. */
  def: TemplateDef;
  /** The one condition of a template; `null` for `custom`. */
  leaf: ConditionNode | null;
  /** Minutes the condition must stay true before the alert starts; 0 alerts at once. */
  waitMinutes: number;
  hours: { enabled: boolean; from: string; to: string };
  /** The rule builder's tree, for `custom`. */
  custom: ConditionNode | null;
}

/** The trackers that measure the age a type alerts on, in the order the person keeps them. */
export function templateTrackers(
  template: TemplateDef,
  definitions: readonly TrackerDefinitionDto[]
): TrackerDefinitionDto[] {
  const categories = template.trackerCategories;
  if (!categories) return [];
  return definitions.filter(
    (d) =>
      !!d.id &&
      d.mode !== TrackerMode.Event &&
      d.category !== undefined &&
      categories.includes(d.category)
  );
}

/** The age, in minutes, a type alerts at when it reads no tracker. */
function fallbackAgeMinutes(template: TemplateDef): number {
  if (template.trackerOnlyAgeHours !== undefined) return template.trackerOnlyAgeHours * 60;
  const leaf = template.build();
  return leaf?.site_age?.minutes ?? leaf?.sensor_age?.minutes ?? 0;
}

/** The types to offer: a type that reads only a tracker needs one to exist. */
export function offeredTemplates(
  templates: readonly TemplateDef[],
  definitions: readonly TrackerDefinitionDto[]
): readonly TemplateDef[] {
  return templates.filter(
    (t) => t.trackerOnlyAgeHours === undefined || templateTrackers(t, definitions).length > 0
  );
}

/** A type's condition on a tracker: its age reaches the tracker's lifespan. */
export function trackerLeaf(template: TemplateDef, tracker: TrackerDefinitionDto): ConditionNode {
  return {
    type: "tracker_age",
    tracker_age: {
      tracker_definition_id: tracker.id ?? "",
      operator: ">=",
      minutes: tracker.lifespanHours ? tracker.lifespanHours * 60 : fallbackAgeMinutes(template),
    },
  };
}

export function newDraft(
  template: TemplateDef,
  definitions: readonly TrackerDefinitionDto[] = []
): AlertDraft {
  const id = template.id;
  const tracker = templateTrackers(template, definitions)[0];
  return {
    template: id,
    def: template,
    leaf: tracker ? trackerLeaf(template, tracker) : template.build(),
    waitMinutes: 0,
    hours: { enabled: false, from: "22:00", to: "07:00" },
    custom: id === "custom" ? ensureCompositeRoot(defaultPayload("threshold")) : null,
  };
}

/**
 * The rule condition a draft stands for: its condition, held for the wait when one is set, and
 * limited to the chosen hours.
 */
export function draftCondition(draft: AlertDraft): ConditionNode | null {
  if (draft.template === "custom") return draft.custom;
  if (!draft.leaf) return null;

  const waits = draft.def.canWait && draft.waitMinutes > 0;
  const main: ConditionNode = waits
    ? { type: "sustained", sustained: { minutes: draft.waitMinutes, child: draft.leaf } }
    : draft.leaf;
  const conditions = draft.hours.enabled
    ? [
        main,
        {
          type: "time_of_day" as const,
          time_of_day: {
            from: draft.hours.from,
            to: draft.hours.to,
            timezone: browserTimeZone(),
          },
        },
      ]
    : [main];
  return { type: "composite", composite: { operator: "and", conditions } };
}

const MIN_GLUCOSE_MGDL = 40;
const MAX_GLUCOSE_MGDL = 400;

/** Why the draft cannot be used yet, or `null` when it can. */
export function draftIssue(draft: AlertDraft): string | null {
  if (draft.template === "custom") {
    return draft.custom?.composite?.conditions.length ? null : "Add at least one condition.";
  }
  const leaf = draft.leaf;
  if (!leaf) return "Choose an alert type.";

  const glucose = leaf.threshold?.value ?? leaf.predicted?.value;
  if (glucose !== undefined && !(glucose >= MIN_GLUCOSE_MGDL && glucose <= MAX_GLUCOSE_MGDL)) {
    return `Enter a glucose level between ${bgText(MIN_GLUCOSE_MGDL)} and ${bgText(MAX_GLUCOSE_MGDL)} ${bgLabel()}.`;
  }
  if (leaf.rate_of_change && !(rateMagnitude(leaf.rate_of_change) > 0)) {
    return "Enter a rate above 0.";
  }
  const minutes =
    leaf.signal_loss?.timeout_minutes ?? leaf.predicted?.within_minutes ?? leaf.loop_stale?.minutes;
  if (minutes !== undefined && !(minutes >= 1)) return "Enter 1 minute or more.";

  const amount =
    leaf.reservoir?.value ??
    leaf.pump_battery?.value ??
    leaf.uploader_battery?.value ??
    leaf.site_age?.minutes ??
    leaf.sensor_age?.minutes;
  if (amount !== undefined && !(amount > 0)) return "Enter a number above 0.";

  if (leaf.tracker_age) {
    if (!leaf.tracker_age.tracker_definition_id) return "Choose a tracker.";
    if (!((leaf.tracker_age.minutes ?? 0) > 0)) return "Enter a number above 0.";
  }

  if (draft.hours.enabled) {
    if (!draft.hours.from || !draft.hours.to) return "Enter a start time and an end time.";
    if (draft.hours.from === draft.hours.to)
      return "The start time and the end time must be different.";
  }
  return null;
}

const MAX_NAME_LENGTH = 80;

/**
 * The name the alert gets when the person does not type one. It is the text a notification shows,
 * so it says the type and the level that started it.
 */
export function suggestName(
  draft: AlertDraft,
  definitions: readonly TrackerDefinitionDto[] = []
): string {
  const name = withQualifiers(trackerName(draft, definitions) ?? baseName(draft), draft);
  return name.length > MAX_NAME_LENGTH ? `${name.slice(0, MAX_NAME_LENGTH - 1).trimEnd()}…` : name;
}

/** An alert on a tracker is named for the tracker, so it says which device is due. */
function trackerName(
  draft: AlertDraft,
  definitions: readonly TrackerDefinitionDto[]
): string | null {
  const id = draft.leaf?.tracker_age?.tracker_definition_id;
  const tracker = id ? definitions.find((d) => d.id === id) : undefined;
  return tracker?.name ? `${tracker.name} change due: ${daysText(ageDays(draft.leaf))}` : null;
}

function baseName(draft: AlertDraft): string {
  const leaf = draft.leaf;
  switch (draft.template) {
    case "urgent_low":
      return `Urgent low: below ${bgText(leaf?.threshold?.value ?? 0)} ${bgLabel()}`;
    case "low":
      return `Low: below ${bgText(leaf?.threshold?.value ?? 0)} ${bgLabel()}`;
    case "high":
      return `High: above ${bgText(leaf?.threshold?.value ?? 0)} ${bgLabel()}`;
    case "falling_fast":
      return `Falling fast: ${ratePerMinuteText(rateMagnitude(leaf?.rate_of_change))}`;
    case "rising_fast":
      return `Rising fast: ${ratePerMinuteText(rateMagnitude(leaf?.rate_of_change))}`;
    case "no_readings":
      return `No readings for ${minutesText(leaf?.signal_loss?.timeout_minutes ?? 0)}`;
    case "urgent_low_soon":
      return `Urgent low soon: below ${bgText(leaf?.predicted?.value ?? 0)} ${bgLabel()} in ${minutesText(leaf?.predicted?.within_minutes ?? 0)}`;
    case "reservoir_low":
      return `Pump reservoir low: ${leaf?.reservoir?.value ?? 0} U`;
    case "pump_battery_low":
      return `Pump battery low: ${typedPercent(leaf?.pump_battery?.value ?? 0)}`;
    case "battery_change_due":
      return `Battery change due: ${daysText(ageDays(leaf))}`;
    case "site_change_due":
      return `Site change due: ${daysText(ageDays(leaf))}`;
    case "sensor_change_due":
      return `Sensor change due: ${daysText(ageDays(leaf))}`;
    case "loop_not_running":
      return `Loop not running for ${minutesText(leaf?.loop_stale?.minutes ?? 0)}`;
    case "phone_battery_low":
      return `Phone battery low: ${typedPercent(leaf?.uploader_battery?.value ?? 0)}`;
    case "custom":
      return summarizeCondition(draft.custom) || "Custom alert";
  }
}

const MINUTES_PER_DAY = 24 * 60;

/** The age a site or sensor type alerts at, in days, to two decimal places. */
export function ageDays(leaf: ConditionNode | null): number {
  const minutes =
    leaf?.tracker_age?.minutes ?? leaf?.site_age?.minutes ?? leaf?.sensor_age?.minutes ?? 0;
  return Math.round((minutes / MINUTES_PER_DAY) * 100) / 100;
}

/** Whether a rate condition bounds a fall: it holds at or below a limit. */
export function isFallRate(p: RateOfChangeCondition | undefined): boolean {
  return p?.operator === "<=" || p?.operator === "<";
}

/** How fast a rate condition's limit is, without its sign, in mg/dL per minute. */
export function rateMagnitude(p: RateOfChangeCondition | undefined): number {
  const value = p?.value ?? 0;
  return isFallRate(p) ? -value : value;
}

/** A rate of `magnitude`, signed for the side `p` bounds. */
export function signedRate(p: RateOfChangeCondition, magnitude: number): number {
  return isFallRate(p) ? -magnitude : magnitude;
}

export function daysToMinutes(days: number): number {
  return Math.round(days * MINUTES_PER_DAY);
}

function withQualifiers(name: string, draft: AlertDraft): string {
  if (draft.template === "custom") return name;
  const waited =
    draft.def.canWait && draft.waitMinutes > 0
      ? `${name} for ${minutesText(draft.waitMinutes)}`
      : name;
  return draft.hours.enabled
    ? `${waited}, ${clockText(draft.hours.from)} to ${clockText(draft.hours.to)}`
    : waited;
}

/** An "HH:mm" time of day in the person's time format. */
function clockText(hhmm: string): string {
  const [hours, minutes] = hhmm.split(":").map(Number);
  if (!Number.isFinite(hours) || !Number.isFinite(minutes)) return hhmm;
  return time(new Date(2000, 0, 1, hours, minutes));
}

/** A tracker's lifespan: in days when it is a whole number of them. */
export function lifespanText(hours: number): string {
  return hours % 24 === 0 ? daysText(hours / 24) : hoursText(hours);
}
