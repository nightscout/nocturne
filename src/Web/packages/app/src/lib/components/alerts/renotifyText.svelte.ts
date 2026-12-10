import type { AlertRuleSettingOptionsResponse } from "@nocturne/api-client";
import { plural } from "#lib/utils/plural.js";

/**
 * The limits the engine holds a repeat to; absent until the setting options
 * load.
 */
type Options = AlertRuleSettingOptionsResponse | undefined;
type Reason = "out_of_range" | "not_whole";

/**
 * The sentence for a refused repeat interval. With the limits it names them;
 * without, it says only what is true of the reason.
 */
export function renotifyIntervalSentence(
  options: Options,
  reason: Reason
): string {
  const min = options?.minRenotifyIntervalMinutes;
  const max = options?.maxRenotifyIntervalMinutes;
  if (min !== undefined && max !== undefined)
    return `The minutes between alerts must be a whole number from ${min} to ${max}.`;
  return reason === "out_of_range"
    ? "The minutes between alerts are out of range."
    : "The minutes between alerts must be a whole number.";
}

/** The sentence for a repeat step whose number of repeats is refused. */
export function renotifyAfterSentence(
  options: Options,
  reason: Reason
): string {
  const min = options?.minRenotifyStepAfter;
  if (min !== undefined)
    return `Each repeat step needs a whole number of repeats, ${min} or more.`;
  return reason === "out_of_range"
    ? "A repeat step has a number of repeats that is out of range."
    : "Each repeat step needs a whole number of repeats.";
}

/** The sentence for a repeat step whose level is refused. */
export function renotifyLevelSentence(
  options: Options,
  reason: Reason
): string {
  const min = options?.minRenotifyLevel;
  const max = options?.maxRenotifyLevel;
  if (min !== undefined && max !== undefined)
    return `Each repeat step needs a level from ${min} to ${max}.`;
  return reason === "out_of_range"
    ? "A repeat step has a level that is out of range."
    : "Each repeat step needs a whole number for its level.";
}

/** The sentence for a repeat with more steps than the engine allows. */
export function renotifyStepsSentence(options: Options): string {
  const max = options?.maxRenotifySteps;
  return max === undefined
    ? "An alert has too many repeat steps."
    : `An alert can have ${plural(max, ["# repeat step", "# repeat steps"])} at most.`;
}

/**
 * The sentence for a step that does not start after more repeats than the step
 * before it.
 */
export function renotifyAfterOrderSentence(): string {
  return "Each repeat step must start after more repeats than the step before it.";
}

/**
 * The sentence for a step that does not use a higher level than the step before
 * it.
 */
export function renotifyLevelOrderSentence(): string {
  return "Each repeat step must use a higher level than the step before it.";
}

/** The sentence for a repeat whose first alert has no channel. */
export function renotifyNoFirstChannelSentence(): string {
  return "The first alert goes to no channel. Set one channel to level 0.";
}
