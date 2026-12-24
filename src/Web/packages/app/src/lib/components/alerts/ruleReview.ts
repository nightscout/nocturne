import type { AlertRuleResponse, AlertRuleSettingOptionsResponse } from "@nocturne/api-client";
import { storedConditionIssuesMessage } from "./conditionIssues.svelte";
import { reasonsNeedOnlyACheck, reviewReasonsMessage } from "./reviewReason.svelte";
import { buildBody, type ConditionNode, type RuleEditorState } from "./types";

type ReviewedRule = Pick<AlertRuleResponse, "reviewReasons" | "conditionIssues">;

/** Why a stored rule needs a review or cannot run as set, or `null` when it does not and can. */
export function ruleReviewMessage(
  rule: ReviewedRule | undefined,
  canChange: boolean,
  options?: AlertRuleSettingOptionsResponse
): string | null {
  const sentences = [
    reviewReasonsMessage(rule?.reviewReasons, canChange),
    storedConditionIssuesMessage(rule?.conditionIssues, canChange, options),
  ].filter((m): m is string => m !== null);
  return sentences.length > 0 ? sentences.join(" ") : null;
}

/**
 * Whether the review asks only for a check and a save. A condition issue always needs an edit: for
 * an old format, the editor leaves out the parts it cannot read, and the server accepts the rest.
 */
export function reviewAllowsUnchangedSave(rule: ReviewedRule | undefined): boolean {
  const reasons = rule?.reviewReasons ?? [];
  return reasons.length > 0 && reasonsNeedOnlyACheck(reasons) && !rule?.conditionIssues?.length;
}

/** A part of a rule that a save would replace with something the person did not choose. */
export type RulePart = "conditions" | "threshold" | "auto_resolve" | "snooze";

const PART_OF_SCOPE: Readonly<Record<string, RulePart>> = {
  auto_resolve: "auto_resolve",
  snooze: "snooze",
};

/**
 * The parts of `rule` that must change before a save. The editor fills in what it cannot read, so
 * an untouched part with an issue is either not what is stored or one the server refuses. A
 * reference to a deleted rule is neither: the editor holds it as stored, and the server takes it on
 * a rule that is off. The server keeps or refuses repeat settings that it cannot use.
 */
export function partsToChange(rule: ReviewedRule | undefined): RulePart[] {
  const parts = new Set<RulePart>();
  if (rule?.reviewReasons?.includes("condition_type_unrecognized")) parts.add("conditions");
  if (rule?.reviewReasons?.includes("legacy_threshold_implausible")) parts.add("threshold");
  for (const { scope, reason } of rule?.conditionIssues ?? []) {
    if (reason === "not_found" || scope === "renotify") continue;
    parts.add(PART_OF_SCOPE[scope ?? ""] ?? "conditions");
  }
  return [...parts];
}

function thresholdLimits(node: ConditionNode | null | undefined): string[] {
  if (!node) return [];
  if (node.type === "threshold")
    return [JSON.stringify([node.threshold?.value, node.threshold?.value_from])];
  const children = [...(node.composite?.conditions ?? []), node.not?.child, node.sustained?.child];
  return children.flatMap(thresholdLimits);
}

type PartValues = Record<Exclude<RulePart, "threshold">, string> & { threshold: string[] };

/** What the editor holds in each part, to compare with {@link partIsChanged}. */
export function partValues(editor: RuleEditorState): PartValues {
  const body = buildBody(editor);
  const { smartSnooze, conditions } = body.clientConfiguration.snooze;
  return {
    conditions: JSON.stringify([body.conditionType, body.conditionParams]),
    threshold: thresholdLimits(editor.condition),
    auto_resolve: JSON.stringify([body.autoResolveEnabled, body.autoResolveParams]),
    snooze: JSON.stringify([smartSnooze, conditions]),
  };
}

/**
 * Whether `part` differs between `loaded` and `now`. A threshold is changed once one of the loaded
 * limits is gone: a second condition beside a limit that is not plausible does not correct it.
 */
export function partIsChanged(part: RulePart, loaded: PartValues, now: PartValues): boolean {
  if (part !== "threshold") return loaded[part] !== now[part];
  if (loaded.threshold.length === 0) return loaded.conditions !== now.conditions;
  return loaded.threshold.some((limit) => !now.threshold.includes(limit));
}
