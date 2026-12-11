import { AlarmUrgency, ClockAlarmSound as Sound, type ClockAlertDto } from "#lib/api/index.js";
import {
  startAlarmSound,
  trackAlarm,
  unlockAlarmAudio,
  watchAlarmAudio,
} from "#lib/audio/alarm-sounds.js";

/** The quiet between two plays of the sound while an alarm sounds. */
const REPEAT_PAUSE_MS = 2000;

/** Whether this device had the sound on, kept across a reload. It names no clock face. */
export const SOUND_ON_KEY = "nocturne:clock-sound-on";

/** A null sound id plays the urgency's default sound. */
interface ClockSound {
  soundId: string | null;
  urgency: AlarmUrgency;
}

const SOUNDS: Record<Sound, ClockSound> = {
  [Sound.Urgent]: { soundId: null, urgency: AlarmUrgency.Urgent },
  [Sound.Alarm]: { soundId: null, urgency: AlarmUrgency.Warning },
};

const CHIME: ClockSound = { soundId: "chime", urgency: AlarmUrgency.Warning };

/** The clock plays its own sound; the wake lock and vibration are the page's concern. */
const PLAY_OPTIONS = { preventSleep: false, vibrate: false } as const;

/**
 * - `off`: a person has not turned the sound on.
 * - `on`: the sound plays while the clock shows an alarm the API says sounds.
 * - `interrupted`: the browser stopped the page's audio; a press starts it again.
 * - `restore`: the sound was on before the page loaded; a press starts it again.
 * - `unavailable`: the browser did not start audio; a press tries again.
 */
export type ClockSoundStatus = "off" | "on" | "interrupted" | "restore" | "unavailable";

function storage(): Storage | null {
  try {
    return typeof localStorage === "undefined" ? null : localStorage;
  } catch (err) {
    if (err instanceof DOMException) return null;
    throw err;
  }
}

/**
 * The sound a public clock plays while it shows an alarm that sounds. It is off until a person
 * turns it on at the screen, because a browser plays audio only after a gesture on the page. Only
 * one play runs at a time: the next starts after the last one has stopped, so a stop always stops
 * the tone that plays. A stop ends only the clock's own play, never another caller's.
 *
 * While it sounds, the clock's alarm is one of the channel's tracked alarms. When another alarm
 * silences it, it does not play over that alarm again, and starts its plays again when it comes
 * back.
 */
export class ClockAlarmSound {
  status = $state<ClockSoundStatus>("off");
  private sound: ClockSound | null = null;
  private generation = 0;
  private playing = false;
  private queue: Promise<void> = Promise.resolve();
  private endPause: (() => void) | null = null;
  private unwatch: (() => void) | null = null;
  private resuming = false;
  private readonly alarm = trackAlarm(() => this.apply());

  constructor() {
    if (storage()?.getItem(SOUND_ON_KEY) === "on") this.status = "restore";
  }

  /** Call in the handler of the click that turns the sound on. */
  async enable(): Promise<void> {
    let unlocked = false;
    try {
      unlocked = await unlockAlarmAudio();
    } catch (err) {
      console.warn("The clock could not start audio:", err);
    }
    if (!unlocked) {
      this.status = "unavailable";
      this.apply();
      return;
    }
    this.status = "on";
    storage()?.setItem(SOUND_ON_KEY, "on");
    this.unwatch ??= watchAlarmAudio((running) => {
      if (!running && this.status === "on") this.status = "interrupted";
      else if (running && this.status === "interrupted") this.status = "on";
      this.apply();
    });
    // A short tone, so the person who turned it on hears that the screen plays sound.
    this.queue = this.queue.then(() => this.play(CHIME, false));
    this.apply();
  }

  disable(): void {
    this.status = "off";
    storage()?.removeItem(SOUND_ON_KEY);
    this.apply();
  }

  /** The alarms the clock shows now. */
  update(alerts: readonly ClockAlertDto[]): void {
    const sounding = alerts.filter((a) => a.sounding && a.sound);
    const sound = sounding.some((a) => a.sound === Sound.Urgent)
      ? Sound.Urgent
      : sounding[0]?.sound;
    this.sound = sound ? SOUNDS[sound] : null;
    if (this.status === "interrupted" && this.sound !== null) void this.resume();
    this.apply();
  }

  /**
   * Asks the browser once to start the page's audio again, which some allow without a new press
   * once a person has pressed on the page. The prompt to start the sound stays until it starts.
   */
  private async resume(): Promise<void> {
    if (this.resuming) return;
    this.resuming = true;
    try {
      if ((await unlockAlarmAudio()) && this.status === "interrupted") {
        this.status = "on";
        this.apply();
      }
    } catch (err) {
      console.warn("The clock could not start audio again:", err);
    } finally {
      this.resuming = false;
    }
  }

  /** Stops the sound for good, as the page goes; the choice kept for this device stays. */
  stop(): void {
    this.sound = null;
    this.unwatch?.();
    this.unwatch = null;
    this.apply();
  }

  private apply(): void {
    const sound = this.status === "on" ? this.sound : null;
    if (!sound) {
      if (this.playing) {
        this.playing = false;
        this.generation++;
        this.endPause?.();
      }
      this.alarm.lower();
      return;
    }
    this.alarm.show(sound.urgency);
    if (this.playing || this.alarm.waiting) return;
    this.playing = true;
    const generation = ++this.generation;
    this.queue = this.queue.then(() => this.run(generation));
  }

  private async run(generation: number): Promise<void> {
    while (generation === this.generation && this.sound) {
      await this.play(this.sound, true);
      if (generation !== this.generation) return;
      if (this.alarm.waiting) {
        this.playing = false;
        return;
      }
      await new Promise<void>((resolve) => {
        this.endPause = resolve;
        setTimeout(resolve, REPEAT_PAUSE_MS);
      });
      this.endPause = null;
    }
  }

  /** `alarm` plays it as the clock's tracked alarm; the chime is not an alarm. */
  private async play({ soundId, urgency }: ClockSound, alarm: boolean): Promise<void> {
    const options = { ...PLAY_OPTIONS, urgency };
    try {
      const playback = alarm
        ? this.alarm.play(soundId, options)
        : startAlarmSound(soundId, options);
      await playback?.done;
    } catch (err) {
      console.warn("The clock alarm sound did not play:", err);
    }
  }
}
