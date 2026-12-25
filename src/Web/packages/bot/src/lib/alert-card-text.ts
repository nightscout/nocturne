import type { AlertRecipient } from "../types.js";

export const CARD_TEXT = {
  unevaluable: "This rule cannot run as set, so it sends no alerts.",
  partlyUnevaluable:
    "This rule sends alerts, but its auto-resolve or smart snooze conditions cannot run as set.",
  repeatUnevaluable:
    "This rule sends alerts, but its repeat settings cannot run as set, so it sends each alert one time only.",
  noLevelZeroChannel:
    "No level 0 channel of this rule sends, so the first alert goes to the next level that has a channel that sends.",
  forecastOff:
    "This rule uses the glucose forecast, but there is no forecast because a therapy setting is not set.",
  openExercise:
    "This rule uses an exercise that started more than 24 hours ago and has no recorded end. Nocturne does not know if the exercise is still active, so this rule possibly does not work as set.",
  openExerciseSilent:
    "This rule uses an exercise that started more than 24 hours ago and has no recorded end. Nocturne does not know if the exercise is still active, so this rule cannot send alerts.",
  openPumpConnection:
    "This rule uses a pump connection problem that started more than 24 hours ago and has no recorded end. Nocturne does not know if the problem is still active, so this rule possibly does not work as set.",
  openPumpConnectionSilent:
    "This rule uses a pump connection problem that started more than 24 hours ago and has no recorded end. Nocturne does not know if the problem is still active, so this rule cannot send alerts.",
  held: "This rule has waited 24 hours for usable data, so it cannot send alerts until usable data comes back.",
  heldClosed:
    "This alert had no usable data for 24 hours, so Nocturne closes the alert. The rule cannot send alerts until usable data comes back.",
};

const CHECK_SETTINGS = "Open the rule, check its settings, and save it.";

/** What to do about a notice of {@link CARD_TEXT}, for a recipient who can change the rule. */
const RULE_INSTRUCTIONS = {
  unevaluable: CHECK_SETTINGS,
  partlyUnevaluable: CHECK_SETTINGS,
  repeatUnevaluable: CHECK_SETTINGS,
  noLevelZeroChannel: "Open the rule and check its channels.",
  openExercise: "Open the rule to set the end. You must have the treatments.readwrite permission.",
  openExerciseSilent:
    "Open the rule to set the end. You must have the treatments.readwrite permission.",
  openPumpConnection:
    "Open the rule to set the end. You must have the devices.readwrite permission.",
  openPumpConnectionSilent:
    "Open the rule to set the end. You must have the devices.readwrite permission.",
  forecastOff: "Open the rule to see which setting.",
} satisfies Partial<Record<keyof typeof CARD_TEXT, string>>;

export function ruleNoticeText(
  notice: keyof typeof RULE_INSTRUCTIONS,
  recipient: AlertRecipient
): string {
  return recipient.canChangeRule
    ? `${CARD_TEXT[notice]} ${RULE_INSTRUCTIONS[notice]}`
    : CARD_TEXT[notice];
}
