const NO_FORECAST =
  "This rule uses the glucose forecast, but there is no forecast because a therapy setting is not set.";

export const CARD_TEXT = {
  unevaluable: "This rule cannot run as set, so it sends no alerts. Open the rule, check its settings, and save it.",
  partlyUnevaluable:
    "This rule sends alerts, but its auto-resolve or smart snooze conditions cannot run as set. Open the rule, check its settings, and save it.",
  repeatUnevaluable:
    "This rule sends alerts, but its repeat settings cannot run as set, so it sends each alert one time only. Open the rule, check its settings, and save it.",
  noLevelZeroChannel:
    "No level 0 channel of this rule sends, so the first alert goes to the next level that has a channel that sends. Open the rule and check its channels.",
  forecastOff: `${NO_FORECAST} Open the rule to see which setting.`,
  /** {@link CARD_TEXT.forecastOff} for a recipient who cannot set it. */
  forecastOffNoFix: NO_FORECAST,
  held: "This rule has waited 24 hours for usable data, so it cannot send alerts until usable data comes back.",
  heldClosed:
    "This alert had no usable data for 24 hours, so Nocturne closes the alert. The rule cannot send alerts until usable data comes back.",
};
