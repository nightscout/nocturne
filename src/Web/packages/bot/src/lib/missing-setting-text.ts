import { MissingTherapySetting } from "@nocturne/api-client";
import type { AlertRecipient } from "../types.js";
import { CARD_TEXT, ruleNoticeText } from "./alert-card-text.js";

export const UNKNOWN_RECIPIENT: AlertRecipient = {
  canSetTherapy: false,
  canChangeRule: false,
  hasFullAccess: false,
};

export const MISSING_SETTING_PHRASES: Record<MissingTherapySetting, string> = {
  [MissingTherapySetting.InsulinActionTime]: "no insulin action time",
  [MissingTherapySetting.CarbRatio]: "no carb ratio",
  [MissingTherapySetting.AbsorptionRate]: "no carbs absorbed per hour",
  [MissingTherapySetting.Sensitivity]: "no insulin sensitivity",
  [MissingTherapySetting.BasalSchedule]: "no basal rates",
  [MissingTherapySetting.Targets]: "no target range",
};

/** What to set and where, for a recipient with full access. */
export const MISSING_SETTING_HELP: Record<MissingTherapySetting, string> = {
  [MissingTherapySetting.InsulinActionTime]:
    "Set a rapid-acting insulin and its action time in Devices.",
  [MissingTherapySetting.CarbRatio]: "Set a carb ratio in the therapy profile.",
  [MissingTherapySetting.AbsorptionRate]: "Set the carbs absorbed per hour in the patient record.",
  [MissingTherapySetting.Sensitivity]: "Set the insulin sensitivity in the therapy profile.",
  [MissingTherapySetting.BasalSchedule]: "Set the basal rates in the therapy profile.",
  [MissingTherapySetting.Targets]: "Set the target range in the therapy profile.",
};

/**
 * Devices is a guided setup page, which opens only for full access; the patient record opens for
 * any writer.
 */
const INSULIN_HELP_WITHOUT_FULL_ACCESS =
  "Set a rapid-acting insulin and its action time in the patient record.";

function helpFor(setting: MissingTherapySetting, recipient: AlertRecipient): string {
  return setting === MissingTherapySetting.InsulinActionTime && !recipient.hasFullAccess
    ? INSULIN_HELP_WITHOUT_FULL_ACCESS
    : MISSING_SETTING_HELP[setting];
}

const isKnownSetting = (setting: string): setting is MissingTherapySetting =>
  Object.hasOwn(MISSING_SETTING_PHRASES, setting);

/**
 * What a forecast-off card says: the missing setting when the payload names one this table has,
 * else the generic line. Only a recipient who can set it is told what to do, and the generic line
 * sends them to the rule only when they can change that too.
 */
export function forecastOffText(setting: string | undefined, recipient: AlertRecipient): string {
  if (setting === undefined || !isKnownSetting(setting)) {
    return recipient.canSetTherapy
      ? ruleNoticeText("forecastOff", recipient)
      : CARD_TEXT.forecastOff;
  }
  const missing = `This rule uses the glucose forecast. Forecast off: ${MISSING_SETTING_PHRASES[setting]} set.`;
  return recipient.canSetTherapy ? `${missing} ${helpFor(setting, recipient)}` : missing;
}
