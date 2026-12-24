import type { RulePart } from "./ruleReview";

interface ReviewText {
  wrong: string;
  fix: string;
  /**
   * The editor holds the rule as it is stored, so a save without an edit does what `fix` says. Left
   * out where the editor can hold a stand-in, or a value that is not plausible.
   */
  onlyCheck?: true;
}

function reviewText(reason: string): ReviewText {
  switch (reason) {
    case "legacy_condition_converted":
      return {
        wrong:
          "This rule is from before the alerts redesign, and Nocturne converted it. Nocturne could not carry over its confirmation readings and hysteresis, so it alerts on the first reading that meets its condition.",
        fix: "Check its conditions and save it.",
        onlyCheck: true,
      };
    case "legacy_threshold_implausible":
      return {
        wrong:
          "This rule is from before the alerts redesign, and Nocturne converted it. Its glucose threshold is missing, is not a number, or is below 40 mg/dL. The value is possibly in mmol/L. Nocturne could not carry over its confirmation readings and hysteresis either.",
        fix: "Correct its threshold and save it.",
      };
    case "condition_type_unrecognized":
      return {
        wrong: "Nocturne does not know the condition type of this rule, so the rule does not run.",
        fix: "Edit its conditions and save it.",
      };
    case "condition_duration_rounded":
      return {
        wrong: "An update rounded the site age or sensor age of this rule to a whole minute.",
        fix: "Check the age and save the rule.",
        onlyCheck: true,
      };
    case "severity_unrecognized":
      return {
        wrong:
          "Nocturne does not know the severity of this rule, so the rule shows it as critical.",
        fix: "Check its severity and save it.",
        onlyCheck: true,
      };
    default:
      return {
        wrong: "This rule was changed by an update.",
        fix: "Edit it and save it.",
      };
  }
}

/**
 * What to tell the reader about a rule an update changed or turned off (the rule's
 * `reviewReasons`), or `null` when none did. What to do about it is only for a reader who can
 * change the rule.
 */
export function reviewReasonsMessage(
  reasons: string[] | undefined,
  canChange: boolean
): string | null {
  if (!reasons?.length) return null;
  return reasons
    .map((reason) => {
      const { wrong, fix } = reviewText(reason);
      return canChange ? [wrong, fix].join(" ") : wrong;
    })
    .join(" ");
}

/** Whether every one of `reasons` asks only for a check and a save. */
export function reasonsNeedOnlyACheck(reasons: string[]): boolean {
  return reasons.every((reason) => reviewText(reason).onlyCheck === true);
}

/** Why Save is not available, by the parts of the rule that must change first. */
export function partsToChangeMessage(parts: readonly RulePart[]): string {
  return parts.map(partToChangeSentence).join(" ");
}

function partToChangeSentence(part: RulePart): string {
  switch (part) {
    case "conditions":
      return "You cannot save this rule until you change its conditions, because the conditions on this page are possibly not the stored conditions.";
    case "threshold":
      return "You cannot save this rule until you correct each glucose threshold that is missing or too low.";
    case "auto_resolve":
      return "You cannot save this rule until you change its auto-resolve conditions, because the conditions on this page are possibly not the stored conditions.";
    case "snooze":
      return "You cannot save this rule until you change its smart snooze conditions, because the conditions on this page are possibly not the stored conditions.";
  }
}
