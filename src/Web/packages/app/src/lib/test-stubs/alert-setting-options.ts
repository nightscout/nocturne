import type { AlertRuleSettingOptionsResponse } from "@nocturne/api-client";

/** What the alert rules' setting-options read answers, for a test that renders the rule editor. */
export const ALERT_SETTING_OPTIONS: AlertRuleSettingOptionsResponse = {
  onUnknownValues: ["hold", "met", "not_met"],
  defaultOnUnknown: "hold",
  defaultGlucoseFreshnessMinutes: 11,
  minGlucoseFreshnessMinutes: 1,
  maxGlucoseFreshnessMinutes: 1440,
  minRenotifyIntervalMinutes: 1,
  maxRenotifyIntervalMinutes: 1440,
  maxRenotifySteps: 9,
  minRenotifyStepAfter: 1,
  minRenotifyLevel: 1,
  maxRenotifyLevel: 9,
};

/**
 * Limits unlike the engine's, so a test fails when the editor holds a fixed
 * number in their place.
 */
export const TIGHT_ALERT_SETTING_OPTIONS: AlertRuleSettingOptionsResponse = {
  ...ALERT_SETTING_OPTIONS,
  minGlucoseFreshnessMinutes: 2,
  maxGlucoseFreshnessMinutes: 720,
  minRenotifyIntervalMinutes: 3,
  maxRenotifyIntervalMinutes: 30,
  maxRenotifySteps: 2,
  minRenotifyStepAfter: 4,
  minRenotifyLevel: 2,
  maxRenotifyLevel: 4,
};
