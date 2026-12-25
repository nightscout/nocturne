import { getEffectiveAlarm } from "#lib/api/generated/uiSettings.generated.remote.js";
import {
  AlarmUrgency,
  type AlarmProfileConfiguration,
  type EffectiveAlarm,
} from "#lib/api/index.js";
import type { AlarmPlayback, AlarmSoundOptions, TrackedAlarm } from "./alarm-sounds.js";

const FAILED_READ_VOLUME = 100;

/**
 * How long an alarm waits for its profile before it treats the read as failed, so a stalled read
 * cannot leave an alarm silent.
 */
const PROFILE_READ_DEADLINE_MS = 5000;

/**
 * Reads what an alarm of the urgency does now, for the alert of a rule or for an in-app alarm.
 * Rejects when the read fails or stalls.
 */
export async function readEffectiveAlarm(
  urgency: AlarmUrgency,
  ruleAlert?: true
): Promise<EffectiveAlarm | null> {
  // The answer depends on the time of day and on settings saved since, so a cached one is stale.
  const query = getEffectiveAlarm({ urgency, ruleAlert });
  let deadline: ReturnType<typeof setTimeout> | undefined;
  const timeout = new Promise<never>((_, reject) => {
    deadline = setTimeout(
      () => reject(new Error("The alarm profile read timed out")),
      PROFILE_READ_DEADLINE_MS
    );
  });
  try {
    await Promise.race([query.refresh(), timeout]);
    return query.current ?? null;
  } finally {
    clearTimeout(deadline);
  }
}

/** An urgent alarm sounds until the person answers it or it goes; a warning plays its sound once. */
function play(
  alarm: TrackedAlarm,
  soundId: string | null,
  options: AlarmSoundOptions
): AlarmPlayback | null {
  return alarm.play(soundId, {
    ...options,
    untilStopped: options.urgency === AlarmUrgency.Urgent,
  });
}

/** Plays the urgency's default sound, for an alarm whose profile could not be read. */
export function playUnreadAlarm(
  alarm: TrackedAlarm,
  urgency: AlarmUrgency
): AlarmPlayback | null {
  return play(alarm, null, { urgency, volume: FAILED_READ_VOLUME });
}

/**
 * The sound, the volumes and the vibration are the server's to give once it has answered; a profile
 * carried over from an earlier alarm has no answer of its own, so it plays as it is stored.
 */
export function playProfile(
  alarm: TrackedAlarm,
  urgency: AlarmUrgency,
  profile: AlarmProfileConfiguration,
  vibrationPattern: number[] | undefined,
  served?: Pick<EffectiveAlarm, "soundId" | "maxVolume" | "startVolume" | "vibrate">
): AlarmPlayback | null {
  return play(alarm, served?.soundId ?? profile.audio?.soundId ?? null, {
    urgency,
    volume: served ? served.maxVolume : profile.audio?.maxVolume,
    ascending: profile.audio?.ascendingVolume,
    startVolume: served ? served.startVolume : profile.audio?.startVolume,
    ascendDurationSeconds: profile.audio?.ascendDurationSeconds,
    vibrate: served ? served.vibrate : profile.vibration?.enabled,
    vibrationPattern,
  });
}

/**
 * Sounds and vibrates an alarm as the server's answer says: the answer can ask for vibration with
 * the sound off, or for neither, and then nothing starts.
 */
export function playAnswer(
  alarm: TrackedAlarm,
  urgency: AlarmUrgency,
  answer: EffectiveAlarm & { profile: AlarmProfileConfiguration }
): AlarmPlayback | null {
  const { profile, vibrationPattern } = answer;
  if (answer.playSound !== false) {
    return playProfile(alarm, urgency, profile, vibrationPattern, answer);
  }
  return answer.vibrate ? alarm.vibrate({ urgency, vibrationPattern }) : null;
}

/** Starts the sound of an alert on the alarm that tracks it; null when nothing started. */
export type RuleAlertSound = (alarm: TrackedAlarm) => AlarmPlayback | null;

/** The last answer for a warning alert in this page. */
let lastWarning: EffectiveAlarm | null = null;

/**
 * The sound of a rule's alert: the one of the alarm profile for its urgency. With the in-app alarm
 * or its sound off it is silent; the alert still shows. A viewer without an account may not read
 * the profiles, so the alert plays the urgency's default sound.
 *
 * A critical alert whose read fails plays that sound too, whatever the switches said before. A
 * warning then does as the last answer said, so a failed read does not undo a sound that is off.
 */
export async function readRuleAlertSound(
  urgency: AlarmUrgency,
  hasAccount: boolean
): Promise<RuleAlertSound> {
  if (!hasAccount) return (alarm) => play(alarm, null, { urgency });

  let answer: EffectiveAlarm | null = null;
  try {
    answer = await readEffectiveAlarm(urgency, true);
  } catch (error) {
    console.error("The alarm profile of an alert could not be read", error);
  }
  if (urgency === AlarmUrgency.Warning) {
    if (answer?.profile) lastWarning = answer;
    else answer = lastWarning;
  }
  const profile = answer?.profile;
  if (!answer || !profile) return (alarm) => playUnreadAlarm(alarm, urgency);
  if (answer.fire === false) return () => null;
  const served = { ...answer, profile };
  return (alarm) => playAnswer(alarm, urgency, served);
}
