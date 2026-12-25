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
  isOutrankedByAlarm,
  stopAlarmSound,
  trackAlarm,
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
 * The profile is null until the server has picked it, or for good when that read failed and no
 * earlier alarm of the same urgency carried one.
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

/** The alarm on screen, in the channel's tracked alarms. */
const screenAlarm = trackAlarm();

/**
 * A less urgent alarm that came while a more urgent one was up. It shows as a banner and plays
 * nothing until the alarms that outrank it go; then it moves to the screen with its sound. While
 * the emergency contacts are open it keeps waiting, and comes back when they close.
 */
let banner = $state<AlarmEvent | null>(null);
const bannerAlarm = trackAlarm(() => {
  if (emergencyView && banner) bannerAlarm.wait(urgencyOf(banner));
  else returnBanner();
});

function returnBanner() {
  const event = banner;
  banner = null;
  if (event) void show(event);
  bannerAlarm.lower();
}

/**
 * The last answer said alarms are switched off, so a new alarm waits for its read before it shows
 * rather than flashing up and going away.
 */
let alarmsOff = false;

/**
 * How long an alarm waits for its profile before it treats the read as failed, so a stalled read
 * cannot leave an alarm silent.
 */
const PROFILE_READ_DEADLINE_MS = 5000;

async function readAlarm(urgency: AlarmUrgency): Promise<EffectiveAlarm | null> {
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

/** The urgency the bridge's level string stands for; the one place the web translates it. */
export function urgencyOf(event: AlarmEvent): AlarmUrgency {
  return event.level === "urgent" ? AlarmUrgency.Urgent : AlarmUrgency.Warning;
}

/** A snooze holds alarms of its own urgency and lower; a louder one breaks through. */
function isHeld(urgency: AlarmUrgency): boolean {
  return (
    snoozeUntil !== null &&
    Date.now() < snoozeUntil &&
    URGENCY_RANK[urgency] <= URGENCY_RANK[snoozedUrgency]
  );
}

/** Keeps the most urgent alarm a snooze held; a later one of the same urgency replaces it. */
function hold(event: AlarmEvent) {
  if (!heldEvent || URGENCY_RANK[urgencyOf(event)] >= URGENCY_RANK[urgencyOf(heldEvent)]) {
    heldEvent = event;
  }
}

function cancelSnoozeTimer() {
  if (snoozeTimer) clearTimeout(snoozeTimer);
  snoozeTimer = null;
}

/**
 * Show the overlay for a SignalR alarm event at once, unless the last answer said alarms are off.
 * An alarm a snooze holds is kept and shown when the snooze ends, unless it was cleared or an alarm
 * at least as urgent showed first. An alarm less urgent than one up on any surface shows as the
 * {@link getBanner} instead, replacing the one there. The sound and flash start when the server has
 * answered, and only as it says. If the read fails, the alarm shows and sounds with the profile an
 * alarm of the same urgency still on screen carried, else with the urgency's default sound.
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
  if (alarmsOff && isOutrankedByAlarm(urgency) && !(await stillFires(urgency))) return;
  if (isOutrankedByAlarm(urgency)) {
    banner = event;
    bannerAlarm.wait(urgency);
    return;
  }
  cancelSnoozeTimer();
  isSnoozed = false;
  snoozeUntil = null;
  return show(event);
}

/**
 * Reads again whether alarms fire, for an alarm that would go to the banner after an answer said
 * they were off: the person may have switched them on since. A failed read counts as on.
 */
async function stillFires(urgency: AlarmUrgency): Promise<boolean> {
  try {
    const answer = await readAlarm(urgency);
    if (answer?.profile) alarmsOff = answer.fire === false;
  } catch (error) {
    console.error("The alarm could not be read", error);
    return true;
  }
  return !alarmsOff;
}

/** Puts the alarm on screen and sounds it as {@link trigger} says, leaving a snooze as it is. */
async function show(event: AlarmEvent) {
  const urgency = urgencyOf(event);
  emergencyView = null;

  const sequence = ++triggerSequence;
  const previous = activeAlarm && urgencyOf(activeAlarm.event) === urgency ? activeAlarm : null;
  const triggeredAt = Date.now();
  const carried: ActiveAlarm = {
    event,
    profile: previous?.profile ?? null,
    emergencyContacts: previous?.emergencyContacts ?? [],
    vibrationPattern: previous?.vibrationPattern,
    triggeredAt,
  };
  if (!alarmsOff) {
    activeAlarm = carried;
    screenAlarm.renew(urgency);
  }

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
      playSound(null, {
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
    stopFlashing();
    activeAlarm = null;
    stopOwnPlayback();
    return;
  }

  activeAlarm = {
    event,
    profile: answer.profile,
    emergencyContacts: answer.emergencyContacts ?? [],
    vibrationPattern: answer.vibrationPattern,
    triggeredAt,
  };
  screenAlarm.renew(urgency);
  if (answer.playSound !== false)
    playProfileSound(answer.profile, urgency, answer.vibrationPattern, answer);
  else if (answer.vibrate) vibrateWithoutSound(urgency, answer.vibrationPattern);
  else screenAlarm.stopUpTo(urgency);
  startFlashing(answer.profile);
}

/**
 * The sound, the volumes and the vibration are the server's to give once it has answered; a profile
 * carried over from an earlier alarm has no answer of its own, so it plays as it is stored.
 */
function playProfileSound(
  profile: AlarmProfileConfiguration,
  urgency: AlarmUrgency,
  vibrationPattern: number[] | undefined,
  served?: Pick<EffectiveAlarm, "soundId" | "maxVolume" | "startVolume" | "vibrate">
) {
  playSound(served?.soundId ?? profile.audio?.soundId ?? null, {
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
function vibrateWithoutSound(urgency: AlarmUrgency, vibrationPattern: number[] | undefined) {
  own(screenAlarm.vibrate({ urgency, vibrationPattern }), urgency, "The alarm could not vibrate");
}

/** An urgent alarm sounds until the person answers it or it goes; a warning plays its sound once. */
function playSound(soundId: string | null, options: AlarmSoundOptions) {
  const untilStopped = options.urgency === AlarmUrgency.Urgent;
  own(
    screenAlarm.play(soundId, { ...options, untilStopped }),
    options.urgency,
    "The alarm sound could not be played"
  );
}

/**
 * Logs the failure of a playback this state started, never throws it. A playback that was dropped
 * or never started ends the screen alarm's earlier one only up to its own urgency, as a playback
 * that replaced it would ({@link AlarmPlayback.stopUpTo}).
 */
function own(playback: AlarmPlayback | null, urgency: AlarmUrgency, failure: string) {
  if (!playback) {
    screenAlarm.stopUpTo(urgency);
    return;
  }
  playback.done.catch((error: unknown) => console.error(failure, error));
}

/**
 * Lowers the alarm on screen, which stops only the playback this state started, so the sound of
 * another caller, such as the critical alert takeover, plays on or comes back. A clear and the
 * alarms-off answer stop it whatever its urgency: they leave no alarm on screen that could be
 * dismissed.
 */
function stopOwnPlayback() {
  screenAlarm.lower();
}

/**
 * Silence the alarm for the profile's default snooze, so continuing alarm events do not re-trigger
 * it.
 */
export function dismiss() {
  snooze();
}

/**
 * Stops every playback, then lowers the alarm on screen, so an alarm of another surface that it
 * silenced, or the banner's alarm, comes back. A snooze already holding the alarm's urgency stays
 * as it is: an alarm that moved from the banner to the screen while a more urgent one was snoozed
 * must not end that snooze early.
 */
export function snooze(minutes?: number) {
  if (!browser) return;
  const snoozeMinutes =
    minutes ?? activeAlarm?.profile?.snooze?.defaultMinutes ?? FAILED_READ_SNOOZE_MINUTES;
  const urgency = activeAlarm ? urgencyOf(activeAlarm.event) : null;
  triggerSequence++;
  stopAlarmSound();
  stopFlashing();
  activeAlarm = null;
  if (urgency === null || !isHeld(urgency)) startSnooze(urgency ?? snoozedUrgency, snoozeMinutes);
  screenAlarm.lower();
}

function startSnooze(urgency: AlarmUrgency, snoozeMinutes: number) {
  snoozedUrgency = urgency;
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

/** Acknowledges only the banner's alarm. */
export function dismissBanner() {
  if (!browser) return;
  banner = null;
  bannerAlarm.lower();
}

/**
 * Silence the alarm as dismiss does and show its emergency contacts until the person closes them or
 * an alarm that is not held arrives. A clear of the alarm from elsewhere leaves them open: the
 * person may be about to call someone.
 */
export function showEmergencyContacts() {
  if (!browser || !activeAlarm?.profile) return;
  const view: EmergencyView = {
    profile: activeAlarm.profile,
    contacts: activeAlarm.emergencyContacts,
  };
  emergencyView = view;
  dismiss();
}

/** Closes the emergency contacts; a banner's alarm that waited for them comes back. */
export function closeEmergencyContacts() {
  emergencyView = null;
  if (banner && !isOutrankedByAlarm(urgencyOf(banner))) returnBanner();
}

/**
 * Clears the alarm on a server all-clear. That is not the person's own dismiss, so it stops only
 * the playback this state started. Returns whether there was an alarm to clear.
 */
export function clear(): boolean {
  if (!browser) return false;
  const held = !!(activeAlarm || banner || heldEvent || isSnoozed);
  triggerSequence++;
  banner = null;
  bannerAlarm.lower();
  stopFlashing();
  activeAlarm = null;
  stopOwnPlayback();
  alarmsOff = false;
  isSnoozed = false;
  snoozeUntil = null;
  heldEvent = null;
  cancelSnoozeTimer();
  return held;
}

/**
 * The shortest time between two flash toggles. The flash fills the screen in a saturated colour, so
 * it stays under three flashes a second (WCAG 2.3.1) whatever interval a profile asks for.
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

/** The less urgent alarm {@link trigger} shows beside a more urgent one, or null. */
export function getBanner(): AlarmEvent | null {
  return banner;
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
