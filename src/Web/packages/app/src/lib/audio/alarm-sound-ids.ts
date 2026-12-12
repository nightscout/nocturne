import { isOneOf } from "#lib/utils/type-guards.js";

/** The sounds the player synthesises, by the id an alarm names them with. */
export const BUILT_IN_SOUND_IDS = [
  "alarm-urgent",
  "alarm-high",
  "alarm-low",
  "alarm-default",
  "alert",
  "chime",
  "bell",
  "siren",
  "beep",
  "soft",
] as const;

export type BuiltInSoundId = (typeof BUILT_IN_SOUND_IDS)[number];

export function isBuiltInSoundId(id: string): id is BuiltInSoundId {
  return isOneOf(BUILT_IN_SOUND_IDS, id);
}
