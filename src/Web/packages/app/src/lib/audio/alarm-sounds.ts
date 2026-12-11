import { randomUUID } from "#lib/utils/index.js";
import { requestScreenWakeLock } from "#lib/utils/screen-wake-lock.svelte.js";
import { AlarmUrgency } from "#lib/api/index.js";
import { URGENCY_RANK } from "./alarm-urgency.js";

/**
 * Alarm Sound Generator and Player
 *
 * Uses native browser APIs:
 * - Web Audio API for sound generation
 * - Notifications API for system notifications
 * - Vibration API for haptic feedback (mobile)
 * - Screen Wake Lock API to prevent sleep during alarms
 *
 * This ensures consistent cross-platform audio without external file dependencies.
 */

export interface AlarmSoundOptions {
  /**
   * The urgency of the alarm the sound is for. {@link playAlarmSound} says what
   * it decides.
   */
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
  minDurationSeconds?: number;
}

type OscillatorType = 'sine' | 'square' | 'sawtooth' | 'triangle';

interface TonePattern {
  frequency: number;
  duration: number;
  type: OscillatorType;
  ramp?: { to: number; duration: number };
}

interface AlarmDefinition {
  name: string;
  description: string;
  patterns: TonePattern[];
  repeatDelay: number; // ms between pattern repeats
  loops: number; // how many times to play the pattern
}

// Alarm sound definitions
const ALARM_DEFINITIONS: Record<string, AlarmDefinition> = {
  'alarm-urgent': {
    name: 'Urgent Alarm',
    description: 'Loud, attention-grabbing alarm for critical alerts',
    patterns: [
      { frequency: 880, duration: 150, type: 'square' },
      { frequency: 0, duration: 50, type: 'sine' }, // silence
      { frequency: 1100, duration: 150, type: 'square' },
      { frequency: 0, duration: 50, type: 'sine' },
      { frequency: 880, duration: 150, type: 'square' },
      { frequency: 0, duration: 50, type: 'sine' },
      { frequency: 1100, duration: 150, type: 'square' },
    ],
    repeatDelay: 300,
    loops: 3,
  },
  'alarm-high': {
    name: 'High Alert',
    description: 'Warning tone for high glucose',
    patterns: [
      { frequency: 659, duration: 200, type: 'sine', ramp: { to: 880, duration: 200 } },
      { frequency: 0, duration: 100, type: 'sine' },
      { frequency: 659, duration: 200, type: 'sine', ramp: { to: 880, duration: 200 } },
      { frequency: 0, duration: 100, type: 'sine' },
      { frequency: 880, duration: 400, type: 'sine' },
    ],
    repeatDelay: 500,
    loops: 2,
  },
  'alarm-low': {
    name: 'Low Alert',
    description: 'Warning tone for low glucose',
    patterns: [
      { frequency: 440, duration: 300, type: 'sine', ramp: { to: 330, duration: 300 } },
      { frequency: 0, duration: 150, type: 'sine' },
      { frequency: 440, duration: 300, type: 'sine', ramp: { to: 330, duration: 300 } },
      { frequency: 0, duration: 150, type: 'sine' },
      { frequency: 330, duration: 500, type: 'sine' },
    ],
    repeatDelay: 400,
    loops: 2,
  },
  'alarm-default': {
    name: 'Default Alarm',
    description: 'Standard alarm sound',
    patterns: [
      { frequency: 523, duration: 200, type: 'sine' },
      { frequency: 0, duration: 100, type: 'sine' },
      { frequency: 659, duration: 200, type: 'sine' },
      { frequency: 0, duration: 100, type: 'sine' },
      { frequency: 784, duration: 300, type: 'sine' },
    ],
    repeatDelay: 400,
    loops: 2,
  },
  'alert': {
    name: 'Alert',
    description: 'General alert sound',
    patterns: [
      { frequency: 587, duration: 150, type: 'triangle' },
      { frequency: 0, duration: 75, type: 'sine' },
      { frequency: 698, duration: 150, type: 'triangle' },
      { frequency: 0, duration: 75, type: 'sine' },
      { frequency: 587, duration: 150, type: 'triangle' },
    ],
    repeatDelay: 300,
    loops: 2,
  },
  'chime': {
    name: 'Chime',
    description: 'Pleasant chime',
    patterns: [
      { frequency: 1047, duration: 100, type: 'sine' },
      { frequency: 1319, duration: 100, type: 'sine' },
      { frequency: 1568, duration: 200, type: 'sine' },
    ],
    repeatDelay: 200,
    loops: 1,
  },
  'bell': {
    name: 'Bell',
    description: 'Bell ring',
    patterns: [
      { frequency: 830, duration: 600, type: 'sine' },
    ],
    repeatDelay: 400,
    loops: 2,
  },
  'siren': {
    name: 'Siren',
    description: 'Emergency siren',
    patterns: [
      { frequency: 600, duration: 500, type: 'sawtooth', ramp: { to: 1200, duration: 500 } },
      { frequency: 1200, duration: 500, type: 'sawtooth', ramp: { to: 600, duration: 500 } },
    ],
    repeatDelay: 0,
    loops: 3,
  },
  'beep': {
    name: 'Beep',
    description: 'Simple beep',
    patterns: [
      { frequency: 800, duration: 200, type: 'square' },
    ],
    repeatDelay: 300,
    loops: 3,
  },
  'soft': {
    name: 'Soft',
    description: 'Gentle, quiet notification',
    patterns: [
      { frequency: 392, duration: 300, type: 'sine' },
      { frequency: 0, duration: 100, type: 'sine' },
      { frequency: 494, duration: 400, type: 'sine' },
    ],
    repeatDelay: 200,
    loops: 1,
  },
};

/**
 * What a playback vibrates when no answer from the server gave it a pattern: an
 * alarm whose profile read failed, the critical alert takeover and a preview.
 */
const UNSERVED_VIBRATION_PATTERN = [200, 100, 200];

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
 * Takes the channel for a new playback and returns its generation, or null when
 * an urgent playback owns it and this one is less urgent. {@link playAlarmSound}
 * states the rule.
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
  if (playback === playbackGeneration && !vibrationRepeats(playback))
    playbackUrgency = null;
}

/** A playback {@link startAlarmSound} or {@link vibrateAlarm} started. */
export interface AlarmPlayback {
  /**
   * Settles when the sound has played every loop or was stopped, or, for a
   * vibration without a sound, once the vibration has started. A vibration that
   * repeats goes on after it.
   */
  readonly done: Promise<void>;
  /**
   * Stops this playback as {@link stopAlarmSound} does while it owns the
   * channel. Once another playback has replaced it, it does nothing.
   */
  stop(): void;
  /**
   * Stops this playback as {@link stop} does, unless it is more urgent than
   * `urgency`: a less urgent alarm must not end a more urgent one.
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
    if (playback === playbackGeneration) stopAlarmSound();
  };
  return {
    done,
    stop,
    stopUpTo: (other) => {
      if (!outranks(urgency, other)) stop();
    },
  };
}
let wakeLock: WakeLockSentinel | null = null;
let activeNotification: Notification | null = null;

function audioContextClass(): typeof AudioContext | undefined {
  if (typeof window === 'undefined') return undefined;
  return window.AudioContext ?? window.webkitAudioContext;
}

function getAudioContext(): AudioContext {
  if (!audioContext) {
    const AudioContextClass = audioContextClass();
    if (!AudioContextClass) throw new Error('This browser has no Web Audio API');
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
  return ctx.state === 'running';
}

// ============================================================================
// Native Browser API Helpers
// ============================================================================

/**
 * Check if the Notifications API is available and permission is granted
 */
function canShowNotifications(): boolean {
  return 'Notification' in window && Notification.permission === 'granted';
}

/**
 * Request permission to show notifications
 */
export async function requestNotificationPermission(): Promise<NotificationPermission> {
  if (!('Notification' in window)) {
    return 'denied';
  }
  return await Notification.requestPermission();
}

/**
 * Get current notification permission status
 */
export function getNotificationPermission(): NotificationPermission | 'unsupported' {
  if (!('Notification' in window)) {
    return 'unsupported';
  }
  return Notification.permission;
}

/**
 * Check if the Vibration API is available
 */
function canVibrate(): boolean {
  return 'vibrate' in navigator;
}

/** The pause between two passes of a vibration that repeats. */
const VIBRATION_REPEAT_PAUSE_MS = 1000;

let repeatingVibration: {
  playback: number;
  timer: ReturnType<typeof setTimeout>;
} | null = null;

/**
 * Vibrates the pattern once, or with `repeat` again after each pass until
 * {@link stopVibration}. {@link playAlarmSound} says which playbacks repeat. It
 * starts nothing for a pattern with no positive duration, or on a device that
 * cannot vibrate.
 */
function startVibration(
  playback: number,
  pattern: number[],
  repeat: boolean
): void {
  if (!vibrates(pattern)) return;
  navigator.vibrate(pattern);
  if (!repeat) return;
  const passMs = pattern.reduce((sum, ms) => sum + ms, 0);
  repeatingVibration = {
    playback,
    timer: setTimeout(
      () => startVibration(playback, pattern, repeat),
      passMs + VIBRATION_REPEAT_PAUSE_MS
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

/**
 * Stop any ongoing vibration
 */
function stopVibration(): void {
  if (repeatingVibration) clearTimeout(repeatingVibration.timer);
  repeatingVibration = null;
  if (canVibrate()) {
    navigator.vibrate(0);
  }
}

/**
 * Request a wake lock to prevent the screen from sleeping
 */
async function requestWakeLock(): Promise<WakeLockSentinel | null> {
  // Runs before the first tone, so no wake lock failure may stop the alarm.
  try {
    return await requestScreenWakeLock();
  } catch (err) {
    console.debug('Wake lock request failed:', err);
    return null;
  }
}

function holdWakeLock(lock: WakeLockSentinel | null): void {
  wakeLock = lock;
  lock?.addEventListener("release", () => {
    if (wakeLock === lock) wakeLock = null;
  });
}

async function dropWakeLock(lock: WakeLockSentinel | null): Promise<void> {
  if (!lock) return;
  try {
    await lock.release();
  } catch {
    // An alarm must not fail because a wake lock could not be released.
  }
  if (wakeLock === lock) wakeLock = null;
}

/**
 * Release the wake lock
 */
function releaseWakeLock(): Promise<void> {
  return dropWakeLock(wakeLock);
}

/**
 * Create a system notification that stays until the person interacts with it
 * and focuses the page when clicked. `silent` leaves the sound to the caller,
 * as an alarm with its own sound does. Null when notifications are not allowed.
 */
export function createSystemNotification(
  title: string,
  body: string,
  tag: string,
  silent: boolean,
): Notification | null {
  if (!canShowNotifications()) {
    return null;
  }

  const notification = new Notification(title, {
    body,
    tag, // Replaces existing notifications with same tag
    icon: '/favicon.png',
    requireInteraction: true,
    silent,
  });
  notification.onclick = () => {
    window.focus();
    notification.close();
  };
  return notification;
}

/**
 * Show the alarm's system notification, replacing the one before it.
 */
function showNotification(title: string, body: string, tag: string = 'alarm'): Notification | null {
  activeNotification?.close();
  activeNotification = createSystemNotification(title, body, tag, true);
  return activeNotification;
}

/**
 * Close any active notification
 */
function closeNotification(): void {
  if (activeNotification) {
    activeNotification.close();
    activeNotification = null;
  }
}

/**
 * Play a single tone
 */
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
 * Play an alarm sound by ID with native browser API integration.
 * Supports both built-in synthesized sounds and custom uploaded sounds.
 *
 * One playback owns the channel, and a new one replaces it. While an urgent
 * playback runs, a playback of lower urgency is dropped: it returns at once,
 * plays nothing and leaves the running one, its wake lock, notification and
 * vibration alone. It is not queued. A playback of the same or higher urgency
 * replaces the running one. {@link vibrateAlarm}, a vibration without a sound,
 * follows the same rule.
 *
 * An urgent playback that vibrates repeats its pattern until it is stopped,
 * after its sound has ended too: until then it is an alarm the person has not
 * acknowledged, so it keeps the channel and its wake lock. Any other playback,
 * and a preview, vibrates its pattern once. {@link stopAlarmSound} stops every
 * playback; {@link AlarmPlayback.stop} stops only its own.
 */
export async function playAlarmSound(
  soundId: string,
  options: AlarmSoundOptions
): Promise<void> {
  await startAlarmSound(soundId, options)?.done;
}

/**
 * Starts a playback as {@link playAlarmSound} does and gives back its handle at
 * once, for a caller that must stop only its own playback. Null when the
 * playback was dropped.
 */
export function startAlarmSound(
  soundId: string,
  options: AlarmSoundOptions
): AlarmPlayback | null {
  return startSound(soundId, options, repeatsVibration(options.urgency));
}

function startSound(
  soundId: string,
  options: AlarmSoundOptions,
  repeatVibration: boolean
): AlarmPlayback | null {
  if (isCustomSound(soundId)) {
    return startCustom(soundId, options, repeatVibration);
  }

  const definition = ALARM_DEFINITIONS[soundId];
  if (!definition) {
    console.warn(`Unknown alarm sound: ${soundId}`);
    return null;
  }

  return startPlayback(options.urgency, (playback) =>
    playBuiltIn(soundId, definition, options, playback, repeatVibration)
  );
}

async function playBuiltIn(
  soundId: string,
  definition: AlarmDefinition,
  options: AlarmSoundOptions,
  playback: number,
  repeatVibration: boolean
): Promise<void> {
  const ended = () => playbackEnded(playback);

  let gainNode: GainNode | undefined;
  try {
    const begun = await beginPlayback(playback, options, repeatVibration, {
      title: definition.name,
      body: definition.description,
      tag: `alarm-${soundId}`,
    });
    if (!begun) return;

    const ctx = getAudioContext();

    await resumeAudio(ctx);
    if (ended()) return;

    gainNode = ctx.createGain();
    currentGainNode = gainNode;
    gainNode.connect(ctx.destination);

    const baseVolume = (options.volume ?? 80) / 100;
    const startVolume = options.ascending
      ? (options.startVolume ?? 20) / 100
      : baseVolume;
    const ascendDuration = (options.ascendDurationSeconds ?? 30) * 1000;

    gainNode.gain.setValueAtTime(startVolume * 0.3, ctx.currentTime); // Scale down to prevent clipping

    if (options.ascending) {
      gainNode.gain.linearRampToValueAtTime(
        baseVolume * 0.3,
        ctx.currentTime + ascendDuration / 1000
      );
    }

    // Calculate natural duration of one loop
    let loopDuration = 0;
    for (const pattern of definition.patterns) {
      loopDuration += pattern.duration;
    }
    loopDuration += definition.repeatDelay;

    // Determine number of loops
    let totalLoops = definition.loops;
    if (options.minDurationSeconds) {
      const minDurationMs = options.minDurationSeconds * 1000;
      const requiredLoops = Math.ceil(minDurationMs / loopDuration);
      totalLoops = Math.max(totalLoops, requiredLoops);
    }

    for (let loop = 0; loop < totalLoops; loop++) {
      if (ended()) break;

      for (const pattern of definition.patterns) {
        if (ended()) break;
        await playTone(ctx, gainNode, pattern, baseVolume);
      }

      if (loop < totalLoops - 1 && definition.repeatDelay > 0) {
        await new Promise(resolve => setTimeout(resolve, definition.repeatDelay));
      }
    }
  } finally {
    gainNode?.disconnect();

    if (playback === playbackGeneration) {
      currentGainNode = null;
      stopRequested = false;
      await endSound(playback);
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
 * Takes the wake lock, shows the notification and starts the vibration the
 * options ask for. False when the playback ended while its wake lock was
 * requested; it then holds none and starts nothing.
 */
async function beginPlayback(
  playback: number,
  options: Omit<AlarmSoundOptions, "urgency">,
  repeatVibration: boolean,
  notice?: PlaybackNotice
): Promise<boolean> {
  if (options.preventSleep !== false) {
    const lock = await requestWakeLock();
    if (playbackEnded(playback)) {
      await dropWakeLock(lock);
      return false;
    }
    holdWakeLock(lock);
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
      options.vibrationPattern ?? UNSERVED_VIBRATION_PATTERN,
      repeatVibration
    );
  }
  return true;
}

/**
 * Releases the wake lock and the vibration, unless the vibration repeats. Both
 * stops act on whatever holds them now, so they run before any await: a newer
 * playback can claim the channel during one.
 */
async function endSound(playback: number): Promise<void> {
  if (vibrationRepeats(playback)) return;
  stopVibration();
  await releaseWakeLock();
}

/**
 * Vibrates for an alarm without a sound. {@link playAlarmSound} states the
 * channel rule it follows. On a device that cannot vibrate, or for a pattern
 * that vibrates not at all, it takes no channel. Only a vibration that repeats
 * holds the wake lock.
 */
export function vibrateAlarm(
  options: Pick<AlarmSoundOptions, "urgency" | "vibrationPattern">
): AlarmPlayback | null {
  const pattern = options.vibrationPattern ?? UNSERVED_VIBRATION_PATTERN;
  if (!vibrates(pattern)) return null;
  const repeat = repeatsVibration(options.urgency);
  return startPlayback(options.urgency, async (playback) => {
    await beginPlayback(
      playback,
      { vibrationPattern: pattern, preventSleep: repeat },
      repeat
    );
  });
}

/**
 * Stop the currently playing alarm sound and clean up all native API resources
 */
export function stopAlarmSound(): void {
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
      currentAudioElement.src = '';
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
  if (navigator.audioSession) navigator.audioSession.type = 'playback';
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
  ctx.addEventListener('statechange', listener);
  return () => ctx.removeEventListener('statechange', listener);
}

/**
 * A preview is the person's own action, so it replaces whatever plays, an
 * urgent alarm included. It plays as urgent for that reason.
 */
export async function previewAlarmSound(
  soundId: string,
  options: Omit<AlarmSoundOptions, "urgency"> = {}
): Promise<void> {
  // For preview, disable notifications and wake lock by default
  await startSound(
    soundId,
    {
      ...options,
      urgency: AlarmUrgency.Urgent,
      showNotification: options.showNotification ?? false,
      preventSleep: options.preventSleep ?? false,
    },
    false
  )?.done;
}

export function stopPreview(): void {
  stopAlarmSound();
}

// ============================================================================
// Custom Sound Storage
// ============================================================================

const CUSTOM_SOUNDS_STORAGE_KEY = 'nocturne-custom-alarm-sounds';
export const MAX_CUSTOM_SOUND_SIZE_MB = 5;
/**
 * Browsers report these files under differing or empty MIME types
 * (`video/webm`, `audio/x-m4a`, `audio/vnd.dlna.adts`, ...), and a data URL
 * decodes only under the canonical one, so a file reported under any other type
 * is stored under the canonical type of its extension.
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
const CUSTOM_SOUND_TYPES = new Set(
  Object.values(CUSTOM_SOUND_TYPE_BY_EXTENSION)
);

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

/**
 * A custom sound the browser will not store; callers word {@link reason} for the
 * person.
 */
export class CustomSoundRejectedError extends Error {
  constructor(readonly reason: CustomSoundRejection) {
    super(`Custom sound rejected: ${reason}`);
    this.name = "CustomSoundRejectedError";
  }
}

/**
 * The canonical MIME type a custom sound is stored and decoded as.
 *
 * @throws {CustomSoundRejectedError} When the file's type or size is not
 *   accepted.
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
 * The file typed as {@link resolveCustomSoundType} resolves it, which is what
 * its data URL needs to decode.
 *
 * @throws {CustomSoundRejectedError} When the file's type or size is not
 *   accepted.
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

/**
 * Load custom sounds from localStorage/IndexedDB
 */
export async function loadCustomSounds(): Promise<CustomAlarmSound[]> {
  if (customSoundsLoaded) {
    return Array.from(customSoundsCache.values());
  }

  try {
    // Try IndexedDB first for larger storage
    const sounds = await loadFromIndexedDB();
    if (sounds) {
      sounds.forEach(s => customSoundsCache.set(s.id, s));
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
      sounds.forEach(s => customSoundsCache.set(s.id, s));
      customSoundsLoaded = true;
      return sounds;
    }
  } catch (err) {
    console.error('Failed to load custom sounds:', err);
  }

  customSoundsLoaded = true;
  return [];
}

// IndexedDB helpers
const DB_NAME = 'nocturne-audio';
const DB_VERSION = 1;
const STORE_NAME = 'custom-sounds';

let database: Promise<IDBDatabase> | null = null;

/**
 * One connection serves every read and write. A connection another tab's
 * upgrade or the browser closes is dropped so the next call opens afresh, as
 * does a failed open.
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
        db.createObjectStore(STORE_NAME, { keyPath: 'id' });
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
      const transaction = db.transaction(STORE_NAME, 'readonly');
      const store = transaction.objectStore(STORE_NAME);
      const request = store.getAll();

      request.onerror = () => reject(request.error);
      request.onsuccess = () => resolve(request.result);
    });
  } catch {
    return null;
  }
}

async function writeToIndexedDB(
  write: (store: IDBObjectStore) => void
): Promise<void> {
  const db = await openDatabase();
  return new Promise((resolve, reject) => {
    const transaction = db.transaction(STORE_NAME, "readwrite");
    write(transaction.objectStore(STORE_NAME));
    transaction.oncomplete = () => resolve();
    transaction.onerror = () => reject(transaction.error);
    transaction.onabort = () => reject(transaction.error);
  });
}

async function writeCustomSound(
  write: (store: IDBObjectStore) => void
): Promise<void> {
  try {
    await writeToIndexedDB(write);
  } catch (err) {
    console.error("Failed to save custom sounds:", err);
    throw new CustomSoundRejectedError("storage-failed");
  }
}

export async function uploadCustomSound(
  file: File,
  name?: string
): Promise<CustomAlarmSound> {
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

/**
 * Get a custom sound by ID
 */
export async function getCustomSound(soundId: string): Promise<CustomAlarmSound | null> {
  await loadCustomSounds();
  return customSoundsCache.get(soundId) ?? null;
}

/**
 * Check if a sound ID is a custom sound
 */
export function isCustomSound(soundId: string): boolean {
  return soundId.startsWith('custom-');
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

function startCustom(
  soundId: string,
  options: AlarmSoundOptions,
  repeatVibration: boolean
): AlarmPlayback | null {
  return startPlayback(options.urgency, (playback) =>
    playCustom(soundId, options, playback, repeatVibration)
  );
}

async function playCustom(
  soundId: string,
  options: AlarmSoundOptions,
  playback: number,
  repeatVibration: boolean
): Promise<void> {
  const ended = () => playbackEnded(playback);

  const sound = await getCustomSound(soundId);
  if (ended()) return;
  if (!sound) {
    throw new Error(`Custom sound not found: ${soundId}`);
  }

  let audio: HTMLAudioElement | undefined;
  let checkStop: ReturnType<typeof setInterval> | undefined;
  try {
    const begun = await beginPlayback(playback, options, repeatVibration, {
      title: "Alarm",
      body: "Custom alarm sound",
      tag: "alarm-custom",
    });
    if (!begun) return;

    // Create and configure audio element
    const element = new Audio(sound.dataUrl);
    audio = element;
    currentAudioElement = element;

    const baseVolume = (options.volume ?? 80) / 100;
    const startVolume = options.ascending
      ? (options.startVolume ?? 20) / 100
      : baseVolume;

    element.volume = startVolume;

    // Handle ascending volume
    if (options.ascending) {
      const ascendDuration = (options.ascendDurationSeconds ?? 30) * 1000;
      const volumeStep = (baseVolume - startVolume) / (ascendDuration / 100);

      const volumeInterval = setInterval(() => {
        if (ended() || !currentAudioElement) {
          clearInterval(volumeInterval);
          return;
        }

        if (element.volume < baseVolume) {
          element.volume = Math.min(baseVolume, element.volume + volumeStep);
        } else {
          clearInterval(volumeInterval);
        }
      }, 100);
    }

    // Play the audio
    try {
      await element.play();
    } catch (err) {
      if (ended()) return;
      throw err;
    }

    // Wait for it to finish or be stopped
    await new Promise<void>((resolve) => {
      element.onended = () => resolve();
      element.onerror = () => resolve();

      // Check periodically if stop was requested
      checkStop = setInterval(() => {
        if (ended()) {
          clearInterval(checkStop);
          resolve();
        }
      }, 100);
    });
  } finally {
    clearInterval(checkStop);
    if (audio && currentAudioElement === audio) {
      audio.pause();
      audio.src = '';
      currentAudioElement = null;
    }

    if (playback === playbackGeneration) {
      stopRequested = false;
      await endSound(playback);
    }
  }
}
