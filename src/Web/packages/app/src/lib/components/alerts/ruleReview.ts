import type { AlertRuleResponse, AlertRuleSettingOptionsResponse } from "@nocturne/api-client";
import { storedConditionIssuesMessage } from "./conditionIssues.svelte";
import { reasonsNeedOnlyACheck, reviewReasonsMessage } from "./reviewReason.svelte";
import { buildBody, childrenOf, type ConditionNode, type RuleEditorState } from "./types";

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

/** The lowest glucose limit the server takes as plausible for a rule it converted, in mg/dL. */
const LOWEST_PLAUSIBLE_LIMIT = 40;

/** Whether a threshold of the tree has no limit, or one that is not plausible. */
function hasImplausibleLimit(node: ConditionNode | null): boolean {
  if (!node) return false;
  if (node.type !== "threshold") return childrenOf(node).some(hasImplausibleLimit);
  if (node.threshold?.value_from) return false;
  return !(Number(node.threshold?.value) >= LOWEST_PLAUSIBLE_LIMIT);
}

/** What the editor holds in each part, for {@link partIsChanged} and {@link partIsSetAgain}. */
export function partValues(editor: RuleEditorState) {
  const body = buildBody(editor);
  const { smartSnooze, conditions } = body.clientConfiguration.snooze;
  return {
    conditions: JSON.stringify([body.conditionType, body.conditionParams]),
    implausible: hasImplausibleLimit(editor.condition),
    auto_resolve: JSON.stringify(body.autoResolveParams ?? null),
    autoResolves: body.autoResolveEnabled,
    snooze: JSON.stringify(conditions),
    snoozes: smartSnooze,
  };
}

type PartValues = ReturnType<typeof partValues>;

/**
 * Whether the person set the conditions of `part`. It stays so when they set them back to what the
 * form held, which is then their choice.
 */
export function partIsSetAgain(part: RulePart, loaded: PartValues, now: PartValues): boolean {
  return part !== "threshold" && loaded[part] !== now[part];
}

/**
 * Whether `part` no longer stops a save while the editor holds `now`. Auto-resolve or smart snooze
 * that is off does nothing, but switching it on again does not set its conditions.
 */
export function partIsChanged(part: RulePart, loaded: PartValues, now: PartValues): boolean {
  if (part === "threshold") return !now.implausible && loaded.conditions !== now.conditions;
  if (part === "auto_resolve" && !now.autoResolves) return true;
  if (part === "snooze" && !now.snoozes) return true;
  return partIsSetAgain(part, loaded, now);
}
