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
import {
  startAlarmSound,
  vibrateAlarm,
  stopAlarmSound,
  type AlarmPlayback,
  type AlarmSoundOptions,
} from "#lib/audio/alarm-sounds.js";
import { URGENCY_RANK } from "#lib/audio/alarm-urgency.js";
import type { AlarmEvent } from "#lib/websocket/types.js";
import { getEffectiveAlarm } from "#lib/api/generated/uiSettings.generated.remote.js";
import {
  AlarmUrgency,
  type AlarmProfileConfiguration,
  type EffectiveAlarm,
  type EmergencyContactConfig,
} from "#lib/api/index.js";

/**
 * The profile is null until the server has picked it, or for good when that
 * read failed and no earlier alarm of the same urgency carried one.
 */
export interface ActiveAlarm {
  event: AlarmEvent;
  profile: AlarmProfileConfiguration | null;
  emergencyContacts: EmergencyContactConfig[];
  /** What the server's answer said the alarm vibrates; absent without one. */
  vibrationPattern?: number[];
  triggeredAt: number;
}

/** What the emergency view shows once the person has asked for it. */
export interface EmergencyView {
  profile: AlarmProfileConfiguration;
  contacts: EmergencyContactConfig[];
}

const FAILED_READ_SOUND_ID = "alarm-default";
const FAILED_READ_VOLUME = 100;
const FAILED_READ_SNOOZE_MINUTES = 15;

let activeAlarm = $state<ActiveAlarm | null>(null);
let emergencyView = $state<EmergencyView | null>(null);
let isSnoozed = $state(false);
let snoozeUntil = $state<number | null>(null);
let snoozedUrgency: AlarmUrgency = AlarmUrgency.Warning;
let snoozeTimer = $state<ReturnType<typeof setTimeout> | null>(null);
let heldEvent: AlarmEvent | null = null;
let isFlashing = $state(false);
let flashInterval = $state<ReturnType<typeof setInterval> | null>(null);
let triggerSequence = 0;
let ownPlayback: AlarmPlayback | null = null;

/**
 * The last answer said alarms are switched off, so a new alarm waits for its
 * read before it shows rather than flashing up and going away.
 */
let alarmsOff = false;

/**
 * How long an alarm waits for its profile before it treats the read as failed,
 * so a stalled read cannot leave an alarm silent.
 */
const PROFILE_READ_DEADLINE_MS = 5000;

async function readAlarm(
  urgency: AlarmUrgency
): Promise<EffectiveAlarm | null> {
  // The answer depends on the time of day and on settings saved since, so a cached one is stale.
  const query = getEffectiveAlarm({ urgency });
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
 * A snooze holds alarms of its own urgency and lower; a louder one breaks
 * through.
 */
function isHeld(urgency: AlarmUrgency): boolean {
  return (
    snoozeUntil !== null &&
    Date.now() < snoozeUntil &&
    URGENCY_RANK[urgency] <= URGENCY_RANK[snoozedUrgency]
  );
}

/**
 * Keeps the most urgent alarm a snooze held; a later one of the same urgency
 * replaces it.
 */
function hold(event: AlarmEvent) {
  if (
    !heldEvent ||
    URGENCY_RANK[urgencyOf(event)] >= URGENCY_RANK[urgencyOf(heldEvent)]
  ) {
    heldEvent = event;
  }
}

function cancelSnoozeTimer() {
  if (snoozeTimer) clearTimeout(snoozeTimer);
  snoozeTimer = null;
}

/**
 * Show the overlay for a SignalR alarm event at once, unless the last answer
 * said alarms are off. An alarm a snooze holds is kept and shown when the
 * snooze ends, unless it was cleared or an alarm at least as urgent showed
 * first. The sound and flash start when the server has answered, and only as it
 * says. If the read fails, the alarm shows and sounds with the profile an alarm
 * of the same urgency still on screen carried, else with the generic sound.
 */
export async function trigger(event: AlarmEvent) {
  if (!browser) return;
  const urgency = urgencyOf(event);
  if (isHeld(urgency)) {
    hold(event);
    return;
  }

  if (heldEvent) {
    const held = heldEvent;
    if (URGENCY_RANK[urgencyOf(held)] > URGENCY_RANK[urgency]) {
      heldEvent = null;
      return trigger(held);
    }
    heldEvent = null;
  }
  cancelSnoozeTimer();
  isSnoozed = false;
  snoozeUntil = null;
  emergencyView = null;

  const sequence = ++triggerSequence;
  const previous =
    activeAlarm && urgencyOf(activeAlarm.event) === urgency
      ? activeAlarm
      : null;
  const triggeredAt = Date.now();
  const carried: ActiveAlarm = {
    event,
    profile: previous?.profile ?? null,
    emergencyContacts: previous?.emergencyContacts ?? [],
    vibrationPattern: previous?.vibrationPattern,
    triggeredAt,
  };
  if (!alarmsOff) activeAlarm = carried;

  let answer: EffectiveAlarm | null = null;
  try {
    answer = await readAlarm(urgency);
  } catch (error) {
    console.error("The alarm could not be read", error);
  }
  if (sequence !== triggerSequence) return;

  if (!answer?.profile) {
    activeAlarm = carried;
    const profile = carried.profile;
    if (!profile) {
      playSound(FAILED_READ_SOUND_ID, {
        urgency,
        volume: FAILED_READ_VOLUME,
      });
      return;
    }
    playProfileSound(profile, urgency, carried.vibrationPattern);
    startFlashing(profile);
    return;
  }

  alarmsOff = answer.fire === false;
  if (alarmsOff) {
    stopOwnPlayback();
    stopFlashing();
    activeAlarm = null;
    return;
  }

  activeAlarm = {
    event,
    profile: answer.profile,
    emergencyContacts: answer.emergencyContacts ?? [],
    vibrationPattern: answer.vibrationPattern,
    triggeredAt,
  };
  if (answer.playSound !== false)
    playProfileSound(answer.profile, urgency, answer.vibrationPattern, answer);
  else if (answer.vibrate)
    vibrateWithoutSound(urgency, answer.vibrationPattern);
  else ownPlayback?.stopUpTo(urgency);
  startFlashing(answer.profile);
}

/**
 * The volumes and the vibration are the server's to give once it has answered;
 * a profile carried over from an earlier alarm has no answer of its own, so it
 * plays as it is stored.
 */
function playProfileSound(
  profile: AlarmProfileConfiguration,
  urgency: AlarmUrgency,
  vibrationPattern: number[] | undefined,
  served?: Pick<EffectiveAlarm, "maxVolume" | "startVolume" | "vibrate">
) {
  playSound(profile.audio?.soundId ?? FAILED_READ_SOUND_ID, {
    urgency,
    volume: served ? served.maxVolume : profile.audio?.maxVolume,
    ascending: profile.audio?.ascendingVolume,
    startVolume: served ? served.startVolume : profile.audio?.startVolume,
    ascendDurationSeconds: profile.audio?.ascendDurationSeconds,
    vibrate: served ? served.vibrate : profile.vibration?.enabled,
    vibrationPattern,
  });
}

/** The server's answer can ask for vibration with the sound off. */
function vibrateWithoutSound(
  urgency: AlarmUrgency,
  vibrationPattern: number[] | undefined
) {
  own(
    vibrateAlarm({ urgency, vibrationPattern }),
    urgency,
    "The alarm could not vibrate"
  );
}

function playSound(soundId: string, options: AlarmSoundOptions) {
  own(
    startAlarmSound(soundId, options),
    options.urgency,
    "The alarm sound could not be played"
  );
}

/**
 * Keeps the handle of a playback this state started and logs its failure, never
 * throws it. A playback that was dropped or never started ends the one this
 * state started before only up to its own urgency, as a playback that replaced
 * it would ({@link AlarmPlayback.stopUpTo}).
 */
function own(
  playback: AlarmPlayback | null,
  urgency: AlarmUrgency,
  failure: string
) {
  if (!playback) {
    ownPlayback?.stopUpTo(urgency);
    return;
  }
  ownPlayback = playback;
  playback.done.catch((error: unknown) => console.error(failure, error));
}

/**
 * Stops only the playback this state started, so the sound of another caller,
 * such as the critical alert takeover, plays on. A clear and the alarms-off
 * answer stop it whatever its urgency: they leave no alarm on screen that could
 * be dismissed.
 */
function stopOwnPlayback() {
  ownPlayback?.stop();
  ownPlayback = null;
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
  if (activeAlarm) snoozedUrgency = urgencyOf(activeAlarm.event);
  triggerSequence++;
  stopAlarmSound();
  ownPlayback = null;
  stopFlashing();
  activeAlarm = null;
  isSnoozed = true;
  snoozeUntil = Date.now() + snoozeMinutes * 60 * 1000;

  cancelSnoozeTimer();
  snoozeTimer = setTimeout(
    () => {
      isSnoozed = false;
      snoozeUntil = null;
      snoozeTimer = null;
      const held = heldEvent;
      heldEvent = null;
      if (held) void trigger(held);
    },
    snoozeMinutes * 60 * 1000
  );
}

/**
 * Silence the alarm as dismiss does and show its emergency contacts until the
 * person closes them or an alarm that is not held arrives. A clear of the alarm
 * from elsewhere leaves them open: the person may be about to call someone.
 */
export function showEmergencyContacts() {
  if (!browser || !activeAlarm?.profile) return;
  const view: EmergencyView = {
    profile: activeAlarm.profile,
    contacts: activeAlarm.emergencyContacts,
  };
  dismiss();
  emergencyView = view;
}

export function closeEmergencyContacts() {
  emergencyView = null;
}

/**
 * Clears the alarm on a server all-clear. That is not the person's own dismiss,
 * so it stops only the playback this state started.
 */
export function clear() {
  if (!browser) return;
  triggerSequence++;
  stopOwnPlayback();
  stopFlashing();
  activeAlarm = null;
  alarmsOff = false;
  isSnoozed = false;
  snoozeUntil = null;
  heldEvent = null;
  cancelSnoozeTimer();
}

/**
 * The shortest time between two flash toggles. The flash fills the screen in a
 * saturated colour, so it stays under three flashes a second (WCAG 2.3.1)
 * whatever interval a profile asks for.
 */
const MIN_FLASH_INTERVAL_MS = 200;

function startFlashing(profile: AlarmProfileConfiguration) {
  stopFlashing();
  if (profile.visual?.screenFlash) {
    flashInterval = setInterval(
      () => {
        isFlashing = !isFlashing;
      },
      Math.max(profile.visual.flashIntervalMs ?? 1000, MIN_FLASH_INTERVAL_MS)
    );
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

export function getEmergencyView(): EmergencyView | null {
  return emergencyView;
}

export function getIsSnoozed(): boolean {
  return isSnoozed;
}

export function getIsFlashing(): boolean {
  return isFlashing;
}
