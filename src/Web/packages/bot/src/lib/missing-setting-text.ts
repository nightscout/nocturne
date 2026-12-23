import { MissingTherapySetting, TherapySource } from "@nocturne/api-client";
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

/**
 * What to set and where, for a recipient with full access and a profile that was entered in
 * Nocturne.
 */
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

/** The settings only the therapy profile holds, by what an app did not send. */
const PROFILE_SETTING_OBJECTS: Partial<Record<MissingTherapySetting, string>> = {
  [MissingTherapySetting.CarbRatio]: "a carb ratio",
  [MissingTherapySetting.Sensitivity]: "an insulin sensitivity",
  [MissingTherapySetting.BasalSchedule]: "basal rates",
  [MissingTherapySetting.Targets]: "a target range",
};

/**
 * What to do about a setting of the therapy profile, which a person sets in Nocturne only when they
 * entered the profile there. An unknown source promises nothing about who sets it.
 */
function profileHelp(
  setting: MissingTherapySetting,
  object: string,
  recipient: AlertRecipient
): string {
  const app = recipient.profileApp;
  switch (recipient.profileSource) {
    case TherapySource.Entered:
      return MISSING_SETTING_HELP[setting];
    case TherapySource.None:
      return recipient.hasFullAccess ? "Enter a therapy profile." : "There is no therapy profile.";
    case TherapySource.Imported:
      return `This profile was imported without ${object}. Copy the profile to set the value in Nocturne.`;
    case TherapySource.Synced:
      return app
        ? `${app} manages this profile and did not send ${object}. Set the value in ${app}, or copy the profile to set it in Nocturne.`
        : `Another app manages this profile and did not send ${object}. Set the value in that app, or copy the profile to set it in Nocturne.`;
    default:
      return "View the therapy profile.";
  }
}

function helpFor(setting: MissingTherapySetting, recipient: AlertRecipient): string {
  const object = PROFILE_SETTING_OBJECTS[setting];
  if (object !== undefined) return profileHelp(setting, object, recipient);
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
