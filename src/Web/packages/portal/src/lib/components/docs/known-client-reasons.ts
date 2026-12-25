/**
 * What each known client does with each API key permission, keyed by software id, then by the
 * permission's base scope (the scope of its read level, or of its only level). The scope is the id
 * because the row name on screen is translated.
 */
export const KNOWN_CLIENT_REASONS: Readonly<Record<string, Readonly<Record<string, string>>>> = {
  "org.loopkit.loop": {
    "glucose.read": "Uploads glucose readings to `/api/v1/entries`.",
    "treatments.read":
      "Uploads and deletes treatments, such as carbs and overrides, on `/api/v1/treatments`.",
    "devices.read": "Uploads the loop status on `/api/v1/devicestatus`.",
    "therapy.read": "Uploads the Loop settings as a profile.",
  },
  "org.nightscout.trio": {
    "glucose.read": "Uploads glucose readings to `/api/v1/entries`.",
    "treatments.read":
      "Uploads treatments, such as insulin, carbs and overrides, to `/api/v1/treatments`.",
    "devices.read": "Uploads the loop status to `/api/v1/devicestatus`.",
    "therapy.read": "Uploads the Trio settings as a profile.",
  },
  "info.nightscout.androidaps": {
    "glucose.read": "Uploads and updates entries.",
    "treatments.read":
      "Uploads treatments. Updates them, for example the end of a temporary basal.",
    "devices.read": "Uploads device status.",
    "therapy.read": "Reads and uploads profiles. Updates the `aaps` settings document.",
    "food.read": "Syncs the food list and its changes.",
  },
};
