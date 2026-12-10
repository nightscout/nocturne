function reviewMessage(reason: string): string {
  switch (reason) {
    case "legacy_condition_converted":
      return "This rule is from before the alerts redesign, and Nocturne converted it. Nocturne could not carry over its confirmation readings and hysteresis, so it alerts on the first reading that meets its condition. Check its conditions and save it.";
    case "legacy_threshold_implausible":
      return "This rule is from before the alerts redesign, and Nocturne converted it. Its glucose threshold is missing, is not a number, or is below 40 mg/dL. The value is possibly in mmol/L. Nocturne could not carry over its confirmation readings and hysteresis either. Check its threshold and save it.";
    case "condition_type_unrecognized":
      return "Nocturne does not know the condition type of this rule, so the rule does not run. Edit its conditions and save it.";
    case "condition_duration_rounded":
      return "An update rounded the site age or sensor age of this rule to a whole minute. Check the age and save the rule.";
    case "severity_unrecognized":
      return "Nocturne does not know the severity of this rule, so the rule shows it as critical. Check its severity and save it.";
    default:
      return "This rule was changed by an update. Check it and save it.";
  }
}

/**
 * What to tell the person about a rule an update changed or turned off (the
 * rule's `reviewReason`), or `null` when none did.
 */
export function reviewReasonMessage(
  reason: string | null | undefined
): string | null {
  if (!reason) return null;
  return reviewMessage(reason);
}
