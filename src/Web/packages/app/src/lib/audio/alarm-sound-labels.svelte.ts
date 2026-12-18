import type { BuiltInSoundId } from "./alarm-sound-ids.js";

function soundNames(): Record<BuiltInSoundId, string> {
  return {
    "alarm-urgent": "Urgent Alarm",
    "alarm-high": "High Alert",
    "alarm-low": "Low Alert",
    "alarm-default": "Default Alarm",
    alert: "Alert",
    chime: "Chime",
    bell: "Bell",
    siren: "Siren",
    beep: "Beep",
    soft: "Soft",
  };
}

function soundDescriptions(): Record<BuiltInSoundId, string> {
  return {
    "alarm-urgent": "Loud, attention-grabbing alarm for critical alerts",
    "alarm-high": "Warning tone for high glucose",
    "alarm-low": "Warning tone for low glucose",
    "alarm-default": "Standard alarm sound",
    alert: "General alert sound",
    chime: "Pleasant chime",
    bell: "Bell ring",
    siren: "Emergency siren",
    beep: "Simple beep",
    soft: "Gentle, quiet notification",
  };
}

/** The name of a built-in alarm sound, keyed by the id the player holds it under. */
export function builtInSoundName(id: BuiltInSoundId): string {
  return soundNames()[id];
}

export function builtInSoundDescription(id: BuiltInSoundId): string {
  return soundDescriptions()[id];
}

/** The system notification a custom sound shows when it plays. */
export function customSoundNotice(): { title: string; body: string } {
  return { title: "Alarm", body: "Custom alarm sound" };
}

/** What an alarm profile says when the sound it names is not on this browser. */
export function missingSoundNotice(): string {
  return "This sound is not on this browser. The default sound plays.";
}

/** What the sound picker shows for a sound that is not on this browser. */
export function missingSoundOption(): string {
  return "Not on this browser";
}

/** The warning before a custom sound that alarm profiles use is deleted. */
export function deleteUsedSoundWarning(soundName: string, profileNames: string[]): string {
  return `Delete "${soundName}"? These profiles use it: ${profileNames.join(", ")}. They play the default sound instead. This cannot be undone.`;
}
