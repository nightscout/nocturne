import { randomUUID } from "#lib/utils/index.js";
import { ScreenWakeLock } from "#lib/utils/screen-wake-lock.svelte.js";
import { AlarmUrgency } from "#lib/api/index.js";
import {
  builtInSoundDescription,
  builtInSoundName,
  customSoundNotice,
} from "./alarm-sound-labels.svelte.js";
import { isBuiltInSoundId, type BuiltInSoundId } from "./alarm-sound-ids.js";
import { URGENCY_RANK } from "./alarm-urgency.js";

/**
 * Alarm Sound Generator and Player
 *
 * Uses native browser APIs:
 *
 * - Web Audio API for sound generation
 * - Notifications API for system notifications
 * - Vibration API for haptic feedback (mobile)
 * - Screen Wake Lock API to prevent sleep during alarms
 *
 * This ensures consistent cross-platform audio without external file dependencies.
 */

export interface AlarmSoundOptions {
  /** The urgency of the alarm the sound is for. {@link playAlarmSound} says what it decides. */
  urgency: AlarmUrgency;
  volume?: number; // 0-100
  ascending?: boolean;
  startVolume?: number; // 0-100, for ascending
  ascendDurationSeconds?: number;
  vibrate?: boolean;
  vibrationPattern?: number[]; // [vibrate, pause, vibrate, ...] in ms
  showNotification?: boolean;
  notificationTitle?: string;
  notificationBody?: string;
  preventSleep?: boolean;
  /** Sounds without an end, as {@link playAlarmSound} says. */
  untilStopped?: boolean;
}

type OscillatorType = "sine" | "square" | "sawtooth" | "triangle";

interface TonePattern {
  frequency: number;
  duration: number;
  type: OscillatorType;
  ramp?: { to: number; duration: number };
}

interface AlarmDefinition {
  patterns: TonePattern[];
  repeatDelay: number; // ms between pattern repeats
  loops: number; // how many times to play the pattern
}

// Alarm sound definitions
const ALARM_DEFINITIONS: Record<BuiltInSoundId, AlarmDefinition> = {
  "alarm-urgent": {
    patterns: [
      { frequency: 880, duration: 150, type: "square" },
      { frequency: 0, duration: 50, type: "sine" }, // silence
      { frequency: 1100, duration: 150, type: "square" },
      { frequency: 0, duration: 50, type: "sine" },
      { frequency: 880, duration: 150, type: "square" },
      { frequency: 0, duration: 50, type: "sine" },
      { frequency: 1100, duration: 150, type: "square" },
    ],
    repeatDelay: 300,
    loops: 3,
  },
  "alarm-high": {
    patterns: [
      { frequency: 659, duration: 200, type: "sine", ramp: { to: 880, duration: 200 } },
      { frequency: 0, duration: 100, type: "sine" },
      { frequency: 659, duration: 200, type: "sine", ramp: { to: 880, duration: 200 } },
      { frequency: 0, duration: 100, type: "sine" },
      { frequency: 880, duration: 400, type: "sine" },
    ],
    repeatDelay: 500,
    loops: 2,
  },
  "alarm-low": {
    patterns: [
      { frequency: 440, duration: 300, type: "sine", ramp: { to: 330, duration: 300 } },
      { frequency: 0, duration: 150, type: "sine" },
      { frequency: 440, duration: 300, type: "sine", ramp: { to: 330, duration: 300 } },
      { frequency: 0, duration: 150, type: "sine" },
      { frequency: 330, duration: 500, type: "sine" },
    ],
    repeatDelay: 400,
    loops: 2,
  },
  "alarm-default": {
    patterns: [
      { frequency: 523, duration: 200, type: "sine" },
      { frequency: 0, duration: 100, type: "sine" },
      { frequency: 659, duration: 200, type: "sine" },
      { frequency: 0, duration: 100, type: "sine" },
      { frequency: 784, duration: 300, type: "sine" },
    ],
    repeatDelay: 400,
    loops: 2,
  },
  alert: {
    patterns: [
      { frequency: 587, duration: 150, type: "triangle" },
      { frequency: 0, duration: 75, type: "sine" },
      { frequency: 698, duration: 150, type: "triangle" },
      { frequency: 0, duration: 75, type: "sine" },
      { frequency: 587, duration: 150, type: "triangle" },
    ],
    repeatDelay: 300,
    loops: 2,
  },
  chime: {
    patterns: [
      { frequency: 1047, duration: 100, type: "sine" },
      { frequency: 1319, duration: 100, type: "sine" },
      { frequency: 1568, duration: 200, type: "sine" },
    ],
    repeatDelay: 200,
    loops: 1,
  },
  bell: {
    patterns: [{ frequency: 830, duration: 600, type: "sine" }],
    repeatDelay: 400,
    loops: 2,
  },
  siren: {
    patterns: [
      { frequency: 600, duration: 500, type: "sawtooth", ramp: { to: 1200, duration: 500 } },
      { frequency: 1200, duration: 500, type: "sawtooth", ramp: { to: 600, duration: 500 } },
    ],
    repeatDelay: 0,
    loops: 3,
  },
  beep: {
    patterns: [{ frequency: 800, duration: 200, type: "square" }],
    repeatDelay: 300,
    loops: 3,
  },
  soft: {
    patterns: [
      { frequency: 392, duration: 300, type: "sine" },
      { frequency: 0, duration: 100, type: "sine" },
      { frequency: 494, duration: 400, type: "sine" },
    ],
    repeatDelay: 200,
    loops: 1,
  },
};

/**
 * What a playback vibrates when no answer from the server gave it a pattern: an alarm whose profile
 * was not read and a preview. It mirrors `AlarmVibrationPatterns.Default` on the server, which
 * `AlarmDefaultMirrorTests` holds it to.
 */
const SERVER_DEFAULT_VIBRATION_PATTERN = [200, 100, 200];

/**
 * The built-in sound an alarm plays when no answer from the server named one, or when the one it
 * named cannot be found. It mirrors `AlarmDefaultSounds` on the server, which
 * `AlarmDefaultMirrorTests` holds it to.
 */
const DEFAULT_SOUND_BY_URGENCY: Readonly<Record<AlarmUrgency, BuiltInSoundId>> = {
  [AlarmUrgency.Urgent]: "alarm-urgent",
  [AlarmUrgency.Warning]: "alarm-default",
};

// Audio context singleton
let audioContext: AudioContext | null = null;
let currentOscillator: OscillatorNode | null = null;
let currentGainNode: GainNode | null = null;
let stopRequested = false;
// Names the playback that owns the shared stop, wake lock and vibration state.
let playbackGeneration = 0;
// The urgency of the playback that owns the channel, null when none does.
let playbackUrgency: AlarmUrgency | null = null;

/**
 * Takes the channel for a new playback and returns its generation, or null when an urgent playback
 * owns it and this one is less urgent. {@link playAlarmSound} states the rule.
 */
function claimChannel(urgency: AlarmUrgency): number | null {
  if (isOutranked(urgency)) return null;
  stopAlarmSound();
  stopRequested = false;
  playbackUrgency = urgency;
  return ++playbackGeneration;
}

function isOutranked(urgency: AlarmUrgency): boolean {
  return playbackUrgency !== null && outranks(playbackUrgency, urgency);
}

function outranks(urgency: AlarmUrgency, other: AlarmUrgency): boolean {
  return URGENCY_RANK[urgency] > URGENCY_RANK[other];
}

function playbackEnded(playback: number): boolean {
  return stopRequested || playback !== playbackGeneration;
}

function releaseChannel(playback: number): void {
  if (playback === playbackGeneration && !vibrationRepeats(playback)) playbackUrgency = null;
}

/** A playback {@link startAlarmSound} or {@link vibrateAlarm} started. */
export interface AlarmPlayback {
  /**
   * Settles when the sound has played every loop or was stopped, or, for a vibration without a
   * sound, once the vibration has started. A vibration that repeats goes on after it.
   */
  readonly done: Promise<void>;
  /**
   * Stops this playback as {@link stopAlarmSound} does while it owns the channel, then lets a
   * waiting {@link TrackedAlarm} come back. Once another playback has replaced it, it does
   * nothing.
   */
  stop(): void;
  /**
   * Stops this playback as {@link stop} does, unless it is more urgent than `urgency`: a less urgent
   * alarm must not end a more urgent one.
   */
  stopUpTo(urgency: AlarmUrgency): void;
}

function startPlayback(
  urgency: AlarmUrgency,
  play: (playback: number) => Promise<void>
): AlarmPlayback | null {
  const playback = claimChannel(urgency);
  if (playback === null) return null;
  const done = (async () => {
    try {
      await play(playback);
    } finally {
      releaseChannel(playback);
    }
  })();
  const stop = () => {
    if (playback !== playbackGeneration) return;
    channelAlarm = null;
    stopAlarmSound();
    bringBack();
  };
  return {
    done,
    stop,
    stopUpTo: (other) => {
      if (!outranks(urgency, other)) stop();
    },
  };
}

/**
 * An alarm a surface shows until the person acknowledges it or it goes: the in-app alarm, the
 * critical alert takeover, the sound of a warning alert and the clock. The channel keeps each one
 * while it is up, so one rule decides which alarm holds the screen and the sound across them.
 *
 * - A less urgent alarm does not take the screen from a more urgent one that is up
 *   ({@link isOutrankedByAlarm}); its surface puts it up waiting instead.
 * - An alarm whose sound another playback replaced, or {@link stopAlarmSound} stopped, also waits.
 * - When a playback stops by its own handle, a preview ends ({@link previewAlarmSound}), or an alarm
 *   is lowered, the most urgent waiting alarm comes back, the one that began to wait last among
 *   equals, unless a more urgent alarm is still up and not waiting, or a playback at least as
 *   urgent still holds the channel. It comes back by the `onReturn` given to {@link trackAlarm},
 *   else by playing its last sound or vibration again from the beginning.
 */
export interface TrackedAlarm {
  /** Puts the alarm up at this urgency, on screen. It keeps waiting if it waits. */
  show(urgency: AlarmUrgency): void;
  /**
   * Puts up the surface's next alarm in place of the one it showed, at this urgency: the earlier
   * alarm no longer waits and will not play again.
   */
  renew(urgency: AlarmUrgency): void;
  /** Puts the alarm up at this urgency, waiting for the alarms that outrank it to go. */
  wait(urgency: AlarmUrgency): void;
  /**
   * Shows the alarm and starts its sound as {@link startAlarmSound} does. It waits when a more
   * urgent playback drops it.
   */
  play(soundId: string | null, options: AlarmSoundOptions): AlarmPlayback | null;
  /** Shows the alarm and starts its vibration as {@link vibrateAlarm} does; it waits as `play` does. */
  vibrate(options: Pick<AlarmSoundOptions, "urgency" | "vibrationPattern">): AlarmPlayback | null;
  /**
   * Stops the alarm's own last playback, the one it played again included, as
   * {@link AlarmPlayback.stopUpTo} does.
   */
  stopUpTo(urgency: AlarmUrgency): void;
  /** The alarm was acknowledged or went: stops its own sound and lets a waiting alarm come back. */
  lower(): void;
  readonly waiting: boolean;
}

interface AlarmState {
  urgency: AlarmUrgency;
  /** The order in which alarms began to wait, null for an alarm that does not wait. */
  waitingSince: number | null;
  playback: AlarmPlayback | null;
  replay: (() => void) | null;
  onReturn: (() => void) | undefined;
}

const upAlarms = new Set<AlarmState>();
let waitSequence = 0;
// The tracked alarm whose playback owns the channel, null when no tracked alarm's does. It is up,
// since lowering it clears this, and a new claim of the channel stops it first.
let channelAlarm: AlarmState | null = null;

/** Starts tracking an alarm for a surface; it is up only once it is shown, waits or plays. */
export function trackAlarm(onReturn?: () => void): TrackedAlarm {
  const state: AlarmState = {
    urgency: AlarmUrgency.Warning,
    waitingSince: null,
    playback: null,
    replay: null,
    onReturn,
  };
  const raise = (urgency: AlarmUrgency) => {
    state.urgency = urgency;
    upAlarms.add(state);
  };
  const take = (urgency: AlarmUrgency, playback: AlarmPlayback | null, replay: () => void) => {
    raise(urgency);
    state.replay = replay;
    if (playback) {
      state.waitingSince = null;
      state.playback = playback;
      channelAlarm = state;
    } else if (isOutranked(urgency)) {
      state.waitingSince ??= ++waitSequence;
    }
    return playback;
  };
  const alarm: TrackedAlarm = {
    show: raise,
    renew: (urgency) => {
      raise(urgency);
      state.waitingSince = null;
      state.replay = null;
    },
    wait: (urgency) => {
      raise(urgency);
      state.waitingSince ??= ++waitSequence;
    },
    play: (soundId, options) =>
      take(options.urgency, startAlarmSound(soundId, options), () =>
        logFailure(alarm.play(soundId, options))
      ),
    vibrate: (options) =>
      take(options.urgency, vibrateAlarm(options), () => logFailure(alarm.vibrate(options))),
    stopUpTo: (urgency) => state.playback?.stopUpTo(urgency),
    lower: () => {
      if (!upAlarms.delete(state)) return;
      state.waitingSince = null;
      if (channelAlarm === state) {
        channelAlarm = null;
        stopAlarmSound();
      }
      bringBack();
    },
    get waiting() {
      return state.waitingSince !== null;
    },
  };
  return alarm;
}

function logFailure(playback: AlarmPlayback | null): void {
  playback?.done.catch((error: unknown) => console.warn("The alarm did not play again", error));
}

/** Whether a tracked alarm more urgent than `urgency` is up. {@link TrackedAlarm} states the rule. */
export function isOutrankedByAlarm(urgency: AlarmUrgency): boolean {
  return [...upAlarms].some((alarm) => outranks(alarm.urgency, urgency));
}

/** Marks the tracked alarm that owns the channel as waiting, as another playback ends it. */
function silenceChannelAlarm(): void {
  const alarm = channelAlarm;
  channelAlarm = null;
  if (alarm && playbackUrgency !== null) alarm.waitingSince = ++waitSequence;
}

/** Brings back the waiting alarm {@link TrackedAlarm} says comes back, if any. */
function bringBack(): void {
  let next: AlarmState | null = null;
  for (const alarm of upAlarms) {
    if (alarm.waitingSince === null) continue;
    if (
      !next ||
      outranks(alarm.urgency, next.urgency) ||
      (alarm.urgency === next.urgency && alarm.waitingSince > (next.waitingSince ?? 0))
    ) {
      next = alarm;
    }
  }
  if (!next) return;
  const comer = next;
  if (playbackUrgency !== null && !outranks(comer.urgency, playbackUrgency)) return;
  if ([...upAlarms].some((a) => a.waitingSince === null && outranks(a.urgency, comer.urgency))) {
    return;
  }
  comer.waitingSince = null;
  (comer.onReturn ?? comer.replay)?.();
}

let wakeLock: ScreenWakeLock | null = null;
let activeNotification: Notification | null = null;

function audioContextClass(): typeof AudioContext | undefined {
  if (typeof window === "undefined") return undefined;
  return window.AudioContext ?? window.webkitAudioContext;
}

function getAudioContext(): AudioContext {
  if (!audioContext) {
    const AudioContextClass = audioContextClass();
    if (!AudioContextClass) throw new Error("This browser has no Web Audio API");
    audioContext = new AudioContextClass();
  }
  return audioContext;
}

/** How long a resume of the audio context may take before the page takes audio as stopped. */
const RESUME_TIMEOUT_MS = 3000;

/**
 * Resumes a context that is not running, which iOS can leave `interrupted` as well as `suspended`.
 * A resume can stay pending for ever without a gesture, so it is given up after a short time.
 */
async function resumeAudio(ctx: AudioContext): Promise<boolean> {
  if (isRunning(ctx)) return true;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const timedOut = new Promise<void>((resolve) => {
    timer = setTimeout(resolve, RESUME_TIMEOUT_MS);
  });
  try {
    await Promise.race([ctx.resume(), timedOut]);
  } finally {
    clearTimeout(timer);
  }
  return isRunning(ctx);
}

function isRunning(ctx: AudioContext): boolean {
  return ctx.state === "running";
}

// ============================================================================
// Native Browser API Helpers
// ============================================================================

/** Check if the Notifications API is available and permission is granted */
function canShowNotifications(): boolean {
  return "Notification" in window && Notification.permission === "granted";
}

/** Request permission to show notifications */
export async function requestNotificationPermission(): Promise<NotificationPermission> {
  if (!("Notification" in window)) {
    return "denied";
  }
  return await Notification.requestPermission();
}

/** Get current notification permission status */
export function getNotificationPermission(): NotificationPermission | "unsupported" {
  if (!("Notification" in window)) {
    return "unsupported";
  }
  return Notification.permission;
}

/** Check if the Vibration API is available */
function canVibrate(): boolean {
  return "vibrate" in navigator;
}

/** The pause between two passes of a vibration that repeats. */
const VIBRATION_REPEAT_PAUSE_MS = 1000;

/**
 * The pause after each pass of a pattern that is one pulse, such as the server's `continuous`,
 * which would otherwise vibrate as often off as on.
 */
const SINGLE_PULSE_REPEAT_PAUSE_MS = 100;

let repeatingVibration: {
  playback: number;
  timer: ReturnType<typeof setTimeout>;
} | null = null;

/**
 * Vibrates the pattern once, or with `repeat` again after each pass until {@link stopVibration}.
 * {@link playAlarmSound} says which playbacks repeat. It starts nothing for a pattern with no
 * positive duration, or on a device that cannot vibrate.
 */
function startVibration(playback: number, pattern: number[], repeat: boolean): void {
  if (!vibrates(pattern)) return;
  navigator.vibrate(pattern);
  if (!repeat) return;
  const passMs = pattern.reduce((sum, ms) => sum + ms, 0);
  repeatingVibration = {
    playback,
    timer: setTimeout(
      () => startVibration(playback, pattern, repeat),
      passMs + (pattern.length === 1 ? SINGLE_PULSE_REPEAT_PAUSE_MS : VIBRATION_REPEAT_PAUSE_MS)
    ),
  };
}

function vibrates(pattern: number[]): boolean {
  return canVibrate() && pattern.some((ms) => ms > 0);
}

function vibrationRepeats(playback: number): boolean {
  return repeatingVibration?.playback === playback;
}

function repeatsVibration(urgency: AlarmUrgency): boolean {
  return urgency === AlarmUrgency.Urgent;
}

/** Stop any ongoing vibration */
function stopVibration(): void {
  if (repeatingVibration) clearTimeout(repeatingVibration.timer);
  repeatingVibration = null;
  if (canVibrate()) {
    navigator.vibrate(0);
  }
}

/** Releases the wake lock */
function releaseWakeLock(): void {
  wakeLock?.stop();
  wakeLock = null;
}

/**
 * Create a system notification that stays until the person interacts with it and focuses the page
 * when clicked. `silent` leaves the sound to the caller, as an alarm with its own sound does. Null
 * when notifications are not allowed.
 */
export function createSystemNotification(
  title: string,
  body: string,
  tag: string,
  silent: boolean
): Notification | null {
  if (!canShowNotifications()) {
    return null;
  }

  const notification = new Notification(title, {
    body,
    tag, // Replaces existing notifications with same tag
    icon: "/favicon.png",
    requireInteraction: true,
    silent,
  });
  notification.onclick = () => {
    window.focus();
    notification.close();
  };
  return notification;
}

/** Show the alarm's system notification, replacing the one before it. */
function showNotification(title: string, body: string, tag: string = "alarm"): Notification | null {
  activeNotification?.close();
  activeNotification = createSystemNotification(title, body, tag, true);
  return activeNotification;
}

/** Close any active notification */
function closeNotification(): void {
  if (activeNotification) {
    activeNotification.close();
    activeNotification = null;
  }
}

/** Play a single tone */
async function playTone(
  ctx: AudioContext,
  gainNode: GainNode,
  pattern: TonePattern,
  _volume: number
): Promise<void> {
  return new Promise((resolve) => {
    if (stopRequested) {
      resolve();
      return;
    }

    if (pattern.frequency === 0) {
      // Silence
      setTimeout(resolve, pattern.duration);
      return;
    }

    const oscillator = ctx.createOscillator();
    currentOscillator = oscillator;

    oscillator.type = pattern.type;
    oscillator.frequency.setValueAtTime(pattern.frequency, ctx.currentTime);

    if (pattern.ramp) {
      oscillator.frequency.linearRampToValueAtTime(
        pattern.ramp.to,
        ctx.currentTime + pattern.ramp.duration / 1000
      );
    }

    oscillator.connect(gainNode);
    oscillator.start();

    setTimeout(() => {
      oscillator.stop();
      oscillator.disconnect();
      currentOscillator = null;
      resolve();
    }, pattern.duration);
  });
}

/**
 * Play an alarm sound by ID with native browser API integration. Supports both built-in synthesized
 * sounds and custom uploaded sounds.
 *
 * One playback owns the channel, and a new one replaces it. While an urgent playback runs, a
 * playback of lower urgency is dropped: it returns at once, plays nothing and leaves the running
 * one, its wake lock, notification and vibration alone. It is not queued. A playback of the same or
 * higher urgency replaces the running one. {@link vibrateAlarm}, a vibration without a sound,
 * follows the same rule.
 *
 * An urgent playback that vibrates repeats its pattern until it is stopped, after its sound has
 * ended too: until then it is an alarm the person has not acknowledged, so it keeps the channel and
 * its wake lock. Any other playback, and a preview, vibrates its pattern once.
 * {@link stopAlarmSound} stops every playback; {@link AlarmPlayback.stop} stops only its own.
 * {@link TrackedAlarm} states when an alarm whose playback was replaced or stopped comes back.
 *
 * A sound whose volume rises plays on through the rise, and then at its maximum volume for as long
 * as it plays without one. A custom sound longer than its rise is at its maximum for at least as
 * long as it rose.
 *
 * With `untilStopped` the sound goes on until it is stopped or replaced. While the browser holds
 * the page's audio back, before a first gesture or during a phone call, it tries again, so the
 * alarm sounds as soon as it can.
 *
 * A null `soundId` plays the urgency's default sound. So does a sound that cannot be found, such as
 * a custom sound deleted or stored in another browser, or that the browser cannot play, in the same
 * playback, so the alarm still sounds and vibrates.
 */
export async function playAlarmSound(
  soundId: string | null,
  options: AlarmSoundOptions
): Promise<void> {
  await startAlarmSound(soundId, options)?.done;
}

/**
 * Starts a playback as {@link playAlarmSound} does and gives back its handle at once, for a caller
 * that must stop only its own playback. Null when the playback was dropped.
 */
export function startAlarmSound(
  soundId: string | null,
  options: AlarmSoundOptions
): AlarmPlayback | null {
  const fallback = DEFAULT_SOUND_BY_URGENCY[options.urgency];
  return startSound(soundId ?? fallback, options, repeatsVibration(options.urgency), fallback);
}

/**
 * `fallback` is the built-in sound played in place of a sound that cannot be found; with none, such
 * a playback plays nothing.
 */
function startSound(
  soundId: string,
  options: AlarmSoundOptions,
  repeatVibration: boolean,
  fallback: BuiltInSoundId | null
): AlarmPlayback | null {
  if (isCustomSound(soundId)) {
    return startPlayback(options.urgency, (playback) =>
      playCustom(soundId, options, playback, repeatVibration, fallback)
    );
  }

  const builtIn = isBuiltInSoundId(soundId) ? soundId : substituteForMissing(soundId, fallback);
  return startPlayback(options.urgency, (playback) =>
    playBuiltIn(builtIn, options, playback, repeatVibration)
  );
}

/**
 * The built-in sound that plays in place of one that cannot be found.
 *
 * @throws {AlarmSoundNotFoundError} When there is no `fallback`.
 */
function substituteForMissing(soundId: string, fallback: BuiltInSoundId | null): BuiltInSoundId {
  const notFound = new AlarmSoundNotFoundError(soundId);
  if (fallback === null) throw notFound;
  console.warn(notFound.message);
  return fallback;
}

/** A sound that cannot be found, built-in or custom, where nothing plays in its place. */
export class AlarmSoundNotFoundError extends Error {
  constructor(readonly soundId: string) {
    super(`Alarm sound not found: ${soundId}`);
    this.name = "AlarmSoundNotFoundError";
  }
}

/**
 * The volumes from 0 to 1, and how long the volume rises: 0 when it is at its maximum from the
 * start.
 */
function volumesOf(options: AlarmSoundOptions) {
  const baseVolume = (options.volume ?? 80) / 100;
  const startVolume = (options.startVolume ?? 20) / 100;
  const riseMs = (options.ascendDurationSeconds ?? 30) * 1000;
  return options.ascending && startVolume < baseVolume && riseMs > 0
    ? { baseVolume, startVolume, riseMs }
    : { baseVolume, startVolume: baseVolume, riseMs: 0 };
}

async function playBuiltIn(
  soundId: BuiltInSoundId,
  options: AlarmSoundOptions,
  playback: number,
  repeatVibration: boolean
): Promise<void> {
  const ended = () => playbackEnded(playback);
  const definition = ALARM_DEFINITIONS[soundId];

  let gainNode: GainNode | undefined;
  try {
    const begun = beginPlayback(playback, options, repeatVibration, {
      title: builtInSoundName(soundId),
      body: builtInSoundDescription(soundId),
      tag: `alarm-${soundId}`,
    });
    if (!begun) return;

    const ctx = getAudioContext();
    const resume = () =>
      options.untilStopped ? resumeAudio(ctx).catch(() => false) : resumeAudio(ctx);

    await resume();
    if (ended()) return;

    gainNode = ctx.createGain();
    currentGainNode = gainNode;
    gainNode.connect(ctx.destination);

    const { baseVolume, startVolume, riseMs } = volumesOf(options);

    gainNode.gain.setValueAtTime(startVolume * 0.3, ctx.currentTime); // Scale down to prevent clipping

    if (riseMs > 0) {
      gainNode.gain.linearRampToValueAtTime(baseVolume * 0.3, ctx.currentTime + riseMs / 1000);
    }

    // Calculate natural duration of one loop
    let loopDuration = 0;
    for (const pattern of definition.patterns) {
      loopDuration += pattern.duration;
    }
    loopDuration += definition.repeatDelay;

    const totalLoops = options.untilStopped
      ? Infinity
      : definition.loops + Math.ceil(riseMs / loopDuration);

    for (let loop = 0; loop < totalLoops; loop++) {
      if (options.untilStopped && loop > 0) await resume();
      if (ended()) break;

      for (const pattern of definition.patterns) {
        if (ended()) break;
        await playTone(ctx, gainNode, pattern, baseVolume);
      }

      if (loop < totalLoops - 1 && definition.repeatDelay > 0) {
        await new Promise((resolve) => setTimeout(resolve, definition.repeatDelay));
      }
    }
  } finally {
    gainNode?.disconnect();

    if (playback === playbackGeneration) {
      currentGainNode = null;
      stopRequested = false;
      endSound(playback);
    }
    // Note: We don't close notification here - let user dismiss it
  }
}

interface PlaybackNotice {
  title: string;
  body: string;
  tag: string;
}

/**
 * Takes the wake lock, shows the notification and starts the vibration the options ask for. False
 * when the playback has ended; it then holds nothing and starts nothing.
 */
function beginPlayback(
  playback: number,
  options: Omit<AlarmSoundOptions, "urgency">,
  repeatVibration: boolean,
  notice?: PlaybackNotice
): boolean {
  if (playbackEnded(playback)) return false;
  if (options.preventSleep !== false) {
    releaseWakeLock();
    wakeLock = new ScreenWakeLock();
    wakeLock.start();
  }

  if (options.showNotification && notice) {
    showNotification(
      options.notificationTitle ?? notice.title,
      options.notificationBody ?? notice.body,
      notice.tag
    );
  }

  if (options.vibrate !== false) {
    startVibration(
      playback,
      options.vibrationPattern ?? SERVER_DEFAULT_VIBRATION_PATTERN,
      repeatVibration
    );
  }
  return true;
}

/** Releases the wake lock and the vibration, unless the vibration repeats. */
function endSound(playback: number): void {
  if (vibrationRepeats(playback)) return;
  stopVibration();
  releaseWakeLock();
}

/**
 * Vibrates for an alarm without a sound. {@link playAlarmSound} states the channel rule it follows.
 * On a device that cannot vibrate, or for a pattern that vibrates not at all, it takes no channel.
 * Only a vibration that repeats holds the wake lock.
 */
export function vibrateAlarm(
  options: Pick<AlarmSoundOptions, "urgency" | "vibrationPattern">
): AlarmPlayback | null {
  const pattern = options.vibrationPattern ?? SERVER_DEFAULT_VIBRATION_PATTERN;
  if (!vibrates(pattern)) return null;
  const repeat = repeatsVibration(options.urgency);
  return startPlayback(options.urgency, async (playback) => {
    beginPlayback(playback, { vibrationPattern: pattern, preventSleep: repeat }, repeat);
  });
}

/** Stop the currently playing alarm sound and clean up all native API resources */
export function stopAlarmSound(): void {
  silenceChannelAlarm();
  stopRequested = true;
  playbackUrgency = null;

  // Stop Web Audio API oscillator
  if (currentOscillator) {
    try {
      currentOscillator.stop();
      currentOscillator.disconnect();
    } catch {
      // Ignore errors if already stopped
    }
    currentOscillator = null;
  }

  if (currentGainNode) {
    try {
      currentGainNode.disconnect();
    } catch {
      // Ignore errors
    }
    currentGainNode = null;
  }

  // Stop custom audio element
  if (currentAudioElement) {
    try {
      currentAudioElement.pause();
      currentAudioElement.src = "";
    } catch {
      // Ignore errors
    }
    currentAudioElement = null;
  }

  // Stop native API resources
  stopVibration();
  closeNotification();
  releaseWakeLock();
}

/**
 * Lets this page play alarm sounds without a further gesture. Call it in the handler of a click:
 * browsers start audio only from a gesture. False when the browser cannot play the sounds now.
 */
export async function unlockAlarmAudio(): Promise<boolean> {
  if (!audioContextClass()) return false;
  // Plays through the silent switch on iOS, as an alarm must.
  if (navigator.audioSession) navigator.audioSession.type = "playback";
  return resumeAudio(getAudioContext());
}

/**
 * Calls `onChange` with whether alarm sounds can play, each time the browser starts or stops the
 * page's audio. Returns the function that stops the calls.
 */
export function watchAlarmAudio(onChange: (running: boolean) => void): () => void {
  if (!audioContextClass()) return () => undefined;
  const ctx = getAudioContext();
  const listener = () => onChange(isRunning(ctx));
  ctx.addEventListener("statechange", listener);
  return () => ctx.removeEventListener("statechange", listener);
}

// The playback of the preview that is running, which {@link stopPreview} stops.
let previewPlayback: AlarmPlayback | null = null;

/**
 * A preview is the person's own action, so it replaces whatever plays, an urgent alarm included. It
 * plays as urgent for that reason. When it ends, by itself or by {@link stopPreview}, a waiting
 * {@link TrackedAlarm} it silenced comes back.
 *
 * @throws {AlarmSoundNotFoundError} When the sound cannot be found, built-in or custom: a preview
 *   plays nothing rather than another sound in its place.
 */
export async function previewAlarmSound(
  soundId: string,
  options: Omit<AlarmSoundOptions, "urgency"> = {}
): Promise<void> {
  if (!(await isSoundOnThisBrowser(soundId))) {
    substituteForMissing(soundId, null);
  }
  // For preview, disable notifications and wake lock by default
  const playback = startSound(
    soundId,
    {
      ...options,
      urgency: AlarmUrgency.Urgent,
      showNotification: options.showNotification ?? false,
      preventSleep: options.preventSleep ?? false,
    },
    false,
    null
  );
  if (!playback) return;
  previewPlayback = playback;
  try {
    await playback.done;
  } finally {
    if (previewPlayback === playback) previewPlayback = null;
    playback.stop();
  }
}

/** Stops the preview that is playing and nothing else; with no preview playing it does nothing. */
export function stopPreview(): void {
  previewPlayback?.stop();
}

// ============================================================================
// Custom Sound Storage
// ============================================================================

const CUSTOM_SOUNDS_STORAGE_KEY = "nocturne-custom-alarm-sounds";
export const MAX_CUSTOM_SOUND_SIZE_MB = 5;
/**
 * Browsers report these files under differing or empty MIME types (`video/webm`, `audio/x-m4a`,
 * `audio/vnd.dlna.adts`, ...), and a data URL decodes only under the canonical one, so a file
 * reported under any other type is stored under the canonical type of its extension.
 */
const CUSTOM_SOUND_TYPE_BY_EXTENSION: Readonly<Record<string, string>> = {
  ".mp3": "audio/mpeg",
  ".wav": "audio/wav",
  ".ogg": "audio/ogg",
  ".flac": "audio/flac",
  ".aac": "audio/aac",
  ".m4a": "audio/mp4",
  ".webm": "audio/webm",
};
const CUSTOM_SOUND_TYPES = new Set(Object.values(CUSTOM_SOUND_TYPE_BY_EXTENSION));

/** The file input's `accept` value for custom sounds. */
export const CUSTOM_SOUND_ACCEPT = [
  ...CUSTOM_SOUND_TYPES,
  ...Object.keys(CUSTOM_SOUND_TYPE_BY_EXTENSION),
].join(",");

export type CustomSoundRejection =
  | "unsupported-type"
  | "too-large"
  | "undecodable"
  | "timed-out"
  | "storage-failed";

/** A custom sound the browser will not store; callers word {@link reason} for the person. */
export class CustomSoundRejectedError extends Error {
  constructor(readonly reason: CustomSoundRejection) {
    super(`Custom sound rejected: ${reason}`);
    this.name = "CustomSoundRejectedError";
  }
}

/**
 * The canonical MIME type a custom sound is stored and decoded as.
 *
 * @throws {CustomSoundRejectedError} When the file's type or size is not accepted.
 */
export function resolveCustomSoundType(file: File): string {
  const dot = file.name.lastIndexOf(".");
  const type = CUSTOM_SOUND_TYPES.has(file.type)
    ? file.type
    : dot < 0
      ? undefined
      : CUSTOM_SOUND_TYPE_BY_EXTENSION[file.name.slice(dot).toLowerCase()];
  if (!type) {
    throw new CustomSoundRejectedError("unsupported-type");
  }
  if (file.size > MAX_CUSTOM_SOUND_SIZE_MB * 1024 * 1024) {
    throw new CustomSoundRejectedError("too-large");
  }
  return type;
}

/**
 * The file typed as {@link resolveCustomSoundType} resolves it, which is what its data URL needs to
 * decode.
 *
 * @throws {CustomSoundRejectedError} When the file's type or size is not accepted.
 */
export function asCanonicalCustomSound(file: File): Blob {
  const type = resolveCustomSoundType(file);
  return file.type === type ? file : new Blob([file], { type });
}
export interface CustomAlarmSound {
  id: string;
  name: string;
  fileName: string;
  mimeType: string;
  size: number;
  /** Base64 encoded audio data */
  dataUrl: string;
  createdAt: string;
}

/** Storage for custom sounds - uses IndexedDB via a simple wrapper */
const customSoundsCache: Map<string, CustomAlarmSound> = new Map();
let customSoundsLoaded = false;

/** Load custom sounds from localStorage/IndexedDB */
export async function loadCustomSounds(): Promise<CustomAlarmSound[]> {
  if (customSoundsLoaded) {
    return Array.from(customSoundsCache.values());
  }

  try {
    // Try IndexedDB first for larger storage
    const sounds = await loadFromIndexedDB();
    if (sounds) {
      sounds.forEach((s) => customSoundsCache.set(s.id, s));
      customSoundsLoaded = true;
      return sounds;
    }
  } catch {
    // Fall back to localStorage
  }

  try {
    const stored = localStorage.getItem(CUSTOM_SOUNDS_STORAGE_KEY);
    if (stored) {
      const sounds: CustomAlarmSound[] = JSON.parse(stored);
      sounds.forEach((s) => customSoundsCache.set(s.id, s));
      customSoundsLoaded = true;
      return sounds;
    }
  } catch (err) {
    console.error("Failed to load custom sounds:", err);
  }

  customSoundsLoaded = true;
  return [];
}

// IndexedDB helpers
const DB_NAME = "nocturne-audio";
const DB_VERSION = 1;
const STORE_NAME = "custom-sounds";

let database: Promise<IDBDatabase> | null = null;

/**
 * One connection serves every read and write. A connection another tab's upgrade or the browser
 * closes is dropped so the next call opens afresh, as does a failed open.
 */
function openDatabase(): Promise<IDBDatabase> {
  if (database) return database;
  const opening = new Promise<IDBDatabase>((resolve, reject) => {
    const request = indexedDB.open(DB_NAME, DB_VERSION);

    request.onerror = () => reject(request.error);
    request.onsuccess = () => {
      const db = request.result;
      db.onversionchange = () => {
        db.close();
        database = null;
      };
      db.onclose = () => {
        database = null;
      };
      resolve(db);
    };

    request.onupgradeneeded = () => {
      const db = request.result;
      if (!db.objectStoreNames.contains(STORE_NAME)) {
        db.createObjectStore(STORE_NAME, { keyPath: "id" });
      }
    };
  });
  database = opening;
  opening.catch(() => {
    database = null;
  });
  return opening;
}

async function loadFromIndexedDB(): Promise<CustomAlarmSound[] | null> {
  try {
    const db = await openDatabase();
    return await new Promise((resolve, reject) => {
      const transaction = db.transaction(STORE_NAME, "readonly");
      const store = transaction.objectStore(STORE_NAME);
      const request = store.getAll();

      request.onerror = () => reject(request.error);
      request.onsuccess = () => resolve(request.result);
    });
  } catch {
    return null;
  }
}

async function writeToIndexedDB(write: (store: IDBObjectStore) => void): Promise<void> {
  const db = await openDatabase();
  return new Promise((resolve, reject) => {
    const transaction = db.transaction(STORE_NAME, "readwrite");
    write(transaction.objectStore(STORE_NAME));
    transaction.oncomplete = () => resolve();
    transaction.onerror = () => reject(transaction.error);
    transaction.onabort = () => reject(transaction.error);
  });
}

async function writeCustomSound(write: (store: IDBObjectStore) => void): Promise<void> {
  try {
    await writeToIndexedDB(write);
  } catch (err) {
    console.error("Failed to save custom sounds:", err);
    throw new CustomSoundRejectedError("storage-failed");
  }
}

export async function uploadCustomSound(file: File, name?: string): Promise<CustomAlarmSound> {
  const audio = asCanonicalCustomSound(file);
  const dataUrl = await readFileAsDataUrl(audio);

  await validateAudioFile(dataUrl);

  const sound: CustomAlarmSound = {
    id: `custom-${randomUUID()}`,
    name: name || file.name.replace(/\.[^.]+$/, ""),
    fileName: file.name,
    mimeType: audio.type,
    size: file.size,
    dataUrl,
    createdAt: new Date().toISOString(),
  };

  await loadCustomSounds();
  await writeCustomSound((store) => store.put(sound));
  customSoundsCache.set(sound.id, sound);

  return sound;
}

export async function deleteCustomSound(soundId: string): Promise<boolean> {
  await loadCustomSounds();

  if (!customSoundsCache.has(soundId)) {
    return false;
  }

  await writeCustomSound((store) => store.delete(soundId));
  customSoundsCache.delete(soundId);
  return true;
}

/** Get a custom sound by ID */
export async function getCustomSound(soundId: string): Promise<CustomAlarmSound | null> {
  await loadCustomSounds();
  return customSoundsCache.get(soundId) ?? null;
}

/**
 * Whether the sound an alarm names plays on this browser: a built-in sound, or a custom sound this
 * browser holds. No sound id is not missing, since the alarm plays the default for its urgency.
 */
export async function isSoundOnThisBrowser(soundId: string | null | undefined): Promise<boolean> {
  if (soundId == null || isBuiltInSoundId(soundId)) return true;
  return isCustomSound(soundId) && (await getCustomSound(soundId)) !== null;
}

/** Check if a sound ID is a custom sound */
export function isCustomSound(soundId: string): boolean {
  return soundId.startsWith("custom-");
}

function readFileAsDataUrl(file: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () =>
      typeof reader.result === "string"
        ? resolve(reader.result)
        : reject(new Error("FileReader did not produce a data URL"));
    reader.onerror = () => reject(reader.error);
    reader.readAsDataURL(file);
  });
}

async function validateAudioFile(dataUrl: string): Promise<void> {
  return new Promise((resolve, reject) => {
    const audio = new Audio();

    audio.onerror = () => {
      clearTimeout(timeout);
      reject(new CustomSoundRejectedError("undecodable"));
    };

    const timeout = setTimeout(() => {
      audio.src = "";
      reject(new CustomSoundRejectedError("timed-out"));
    }, 10000);

    audio.oncanplaythrough = () => {
      clearTimeout(timeout);
      audio.src = "";
      resolve();
    };

    audio.src = dataUrl;
    audio.load();
  });
}

// ============================================================================
// Custom Sound Playback
// ============================================================================

let currentAudioElement: HTMLAudioElement | null = null;

async function playCustom(
  soundId: string,
  options: AlarmSoundOptions,
  playback: number,
  repeatVibration: boolean,
  fallback: BuiltInSoundId | null
): Promise<void> {
  const ended = () => playbackEnded(playback);

  const sound = await getCustomSound(soundId);
  if (ended()) return;
  if (!sound) {
    return playBuiltIn(substituteForMissing(soundId, fallback), options, playback, repeatVibration);
  }

  let audio: HTMLAudioElement | undefined;
  let checkStop: ReturnType<typeof setInterval> | undefined;
  let rise: ReturnType<typeof setInterval> | undefined;
  let unplayable = false;
  let substitute: BuiltInSoundId | null = null;
  try {
    const begun = beginPlayback(playback, options, repeatVibration, {
      ...customSoundNotice(),
      tag: "alarm-custom",
    });
    if (!begun) return;

    // Create and configure audio element
    const element = new Audio(sound.dataUrl);
    audio = element;
    currentAudioElement = element;

    const { baseVolume, startVolume, riseMs } = volumesOf(options);

    element.volume = startVolume;

    // Play the audio
    try {
      await element.play();
    } catch (err) {
      if (ended()) return;
      const heldBack = err instanceof DOMException && err.name === "NotAllowedError";
      if (heldBack ? !options.untilStopped : fallback === null) throw err;
      unplayable = !heldBack;
    }

    const startedAt = performance.now();
    if (riseMs > 0) {
      rise = setInterval(() => {
        const risen = Math.min(1, (performance.now() - startedAt) / riseMs);
        element.volume = startVolume + (baseVolume - startVolume) * risen;
        if (risen === 1) clearInterval(rise);
      }, 100);
    }

    // Wait for it to finish or be stopped
    let plays = 0;
    await new Promise<void>((resolve) => {
      if (unplayable) return resolve();
      const playAgain = () => {
        element.play().catch(() => {
          if (!options.untilStopped) resolve();
        });
      };
      element.onended = () => {
        const elapsed = performance.now() - startedAt;
        const onePlay = elapsed / ++plays;
        const lastsLongEnough =
          !options.untilStopped && elapsed >= riseMs + Math.min(onePlay, riseMs);
        if (lastsLongEnough || ended()) resolve();
        else playAgain();
      };
      element.onerror = () => {
        unplayable = true;
        resolve();
      };

      checkStop = setInterval(() => {
        if (ended()) {
          clearInterval(checkStop);
          resolve();
        } else if (options.untilStopped && element.paused) {
          playAgain();
        }
      }, 100);
    });
    if (unplayable && !ended()) substitute = fallback;
  } finally {
    clearInterval(checkStop);
    clearInterval(rise);
    if (audio) audio.onended = audio.onerror = null;
    if (audio && currentAudioElement === audio) {
      audio.pause();
      audio.src = "";
      currentAudioElement = null;
    }

    if (playback === playbackGeneration && substitute === null) {
      stopRequested = false;
      endSound(playback);
    }
  }
  if (substitute === null) return;
  console.warn(`The browser could not play the alarm sound ${soundId}`);
  // The playback goes on, so what it holds already is not started again.
  await playBuiltIn(
    substitute,
    { ...options, vibrate: false, showNotification: false, preventSleep: false },
    playback,
    repeatVibration
  );
}
