import type { AlarmProfileConfiguration } from "#lib/api/index.js";

/**
 * No sound chosen leaves the id out, which the server stores as null and answers with the sound of
 * the alarm's urgency.
 */
export function withSound(profile: AlarmProfileConfiguration, soundId: string) {
  return { ...profile, audio: { ...profile.audio, soundId: soundId.trim() || undefined } };
}
