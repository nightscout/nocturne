// Alarm state management using Svelte 5 runes
// Connects SignalR alarm events to audio playback and the existing AlarmActiveView overlay
//
// This state is module-level, which on the server means one copy shared by every
// concurrent request. That is only safe because nothing writes it there: alarms
// arrive over SignalR, which is browser-only, and every mutating entry point
// below bails out when `browser` is false. Keep that guard on anything new — a
// server-side write here would show one tenant's alarm to whoever else was
// mid-render.
import { browser } from "$app/env";
import { playAlarmSound, stopAlarmSound } from "#lib/audio/alarm-sounds.js";
import type { AlarmEvent } from "#lib/websocket/types.js";
import { getEffectiveAlarmProfile } from "#lib/api/generated/uiSettings.generated.remote.js";
import {
  AlarmUrgency,
  type AlarmProfileConfiguration,
} from "#lib/api/index.js";

/**
 * The profile is null until the server has picked it, or for good when that
 * read failed and no earlier alarm of the same urgency carried one.
 */
export interface ActiveAlarm {
  event: AlarmEvent;
  profile: AlarmProfileConfiguration | null;
  triggeredAt: number;
}

const FAILED_READ_SOUND_ID = "alarm-default";
const FAILED_READ_VOLUME = 100;
const FAILED_READ_SNOOZE_MINUTES = 15;

let activeAlarm = $state<ActiveAlarm | null>(null);
let isSnoozed = $state(false);
let snoozeUntil = $state<number | null>(null);
let snoozeTimer = $state<ReturnType<typeof setTimeout> | null>(null);
let isFlashing = $state(false);
let flashInterval = $state<ReturnType<typeof setInterval> | null>(null);
let triggerSequence = 0;

/**
 * How long an alarm waits for its profile before it treats the read as failed,
 * so a stalled read cannot leave an alarm silent.
 */
const PROFILE_READ_DEADLINE_MS = 5000;

async function readProfile(
  urgency: AlarmUrgency
): Promise<AlarmProfileConfiguration | null> {
  // The answer depends on the time of day and on settings saved since, so a cached one is stale.
  const query = getEffectiveAlarmProfile({ urgency });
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

/**
 * The urgency the bridge's level string stands for; the one place the web
 * translates it.
 */
export function urgencyOf(event: AlarmEvent): AlarmUrgency {
  return event.level === "urgent" ? AlarmUrgency.Urgent : AlarmUrgency.Warning;
}

/**
 * Show the overlay for a SignalR alarm event at once. The sound and flash start
 * when the server has picked the profile. If the read fails, the alarm sounds
 * with the profile an alarm of the same urgency still on screen carried, else
 * with the generic sound.
 */
export async function trigger(event: AlarmEvent) {
  if (!browser) return;
  if (isSnoozed && snoozeUntil && Date.now() < snoozeUntil) {
    return;
  }

  isSnoozed = false;
  snoozeUntil = null;

  const sequence = ++triggerSequence;
  const urgency = urgencyOf(event);
  const previous = activeAlarm;
  activeAlarm = {
    event,
    profile:
      previous && urgencyOf(previous.event) === urgency
        ? previous.profile
        : null,
    triggeredAt: Date.now(),
  };

  let profile: AlarmProfileConfiguration | null = null;
  let read = true;
  try {
    profile = await readProfile(urgency);
  } catch (error) {
    read = false;
    console.error("The alarm profile could not be read", error);
  }
  if (sequence !== triggerSequence || !activeAlarm) return;

  if (!read) profile = activeAlarm.profile;

  activeAlarm = { event, profile, triggeredAt: activeAlarm.triggeredAt };

  if (!profile) {
    void playSound(FAILED_READ_SOUND_ID, { volume: FAILED_READ_VOLUME });
    return;
  }

  if (profile.audio?.enabled) {
    void playSound(profile.audio.soundId ?? FAILED_READ_SOUND_ID, {
      volume: profile.audio.maxVolume,
      ascending: profile.audio.ascendingVolume,
      startVolume: profile.audio.startVolume,
      ascendDurationSeconds: profile.audio.ascendDurationSeconds,
      vibrate: profile.vibration?.enabled,
    });
  }

  startFlashing(profile);
}

/**
 * Resolves only when the sound has played every loop; a rejection is logged,
 * never thrown.
 */
async function playSound(
  soundId: string,
  options: Parameters<typeof playAlarmSound>[1]
) {
  try {
    await playAlarmSound(soundId, options);
  } catch (error) {
    console.error("The alarm sound could not be played", error);
  }
}

/**
 * Silence the alarm for the profile's default snooze, so continuing alarm
 * events do not re-trigger it.
 */
export function dismiss() {
  snooze();
}

export function snooze(minutes?: number) {
  if (!browser) return;
  const snoozeMinutes =
    minutes ??
    activeAlarm?.profile?.snooze?.defaultMinutes ??
    FAILED_READ_SNOOZE_MINUTES;
  triggerSequence++;
  stopAlarmSound();
  stopFlashing();
  activeAlarm = null;
  isSnoozed = true;
  snoozeUntil = Date.now() + snoozeMinutes * 60 * 1000;

  if (snoozeTimer) clearTimeout(snoozeTimer);
  snoozeTimer = setTimeout(
    () => {
      isSnoozed = false;
      snoozeUntil = null;
      snoozeTimer = null;
    },
    snoozeMinutes * 60 * 1000
  );
}

export function clear() {
  if (!browser) return;
  triggerSequence++;
  stopAlarmSound();
  stopFlashing();
  activeAlarm = null;
  isSnoozed = false;
  snoozeUntil = null;
  if (snoozeTimer) {
    clearTimeout(snoozeTimer);
    snoozeTimer = null;
  }
}

function startFlashing(profile: AlarmProfileConfiguration) {
  stopFlashing();
  if (profile.visual?.screenFlash) {
    flashInterval = setInterval(() => {
      isFlashing = !isFlashing;
    }, profile.visual.flashIntervalMs ?? 1000);
  }
}

function stopFlashing() {
  if (flashInterval) {
    clearInterval(flashInterval);
    flashInterval = null;
  }
  isFlashing = false;
}

export function getActiveAlarm(): ActiveAlarm | null {
  return activeAlarm;
}

export function getIsSnoozed(): boolean {
  return isSnoozed;
}

export function getIsFlashing(): boolean {
  return isFlashing;
}
