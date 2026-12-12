import type { UserDisplayPreferences } from "@nocturne/api-client";

/**
 * The preferences without a prediction horizon the API does not offer. A device can hold one in
 * localStorage or the cookie from an older build, and the API refuses the whole write for it, so
 * every other preference on that write would be lost too. Without the offered list nothing is
 * dropped.
 */
export function withOfferedPredictionMinutes(
  prefs: UserDisplayPreferences,
  offered: readonly number[] | undefined
): UserDisplayPreferences {
  const minutes = prefs.prediction?.minutes;
  if (minutes === undefined || offered === undefined || offered.includes(minutes)) return prefs;
  return { ...prefs, prediction: { ...prefs.prediction, minutes: undefined } };
}
