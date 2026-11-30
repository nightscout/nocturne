import { AlertRuleSeverity, type ClockAlertDto } from "#lib/api/index.js";
import { playAlarmSound, stopAlarmSound, unlockAlarmAudio } from "#lib/audio/alarm-sounds.js";

/** The quiet between two plays of the sound while an alarm stays loud. */
const REPEAT_PAUSE_MS = 2000;

/**
 * Whether an alarm the clock shows is still loud: nobody acknowledged it, it is not snoozed or
 * silent, and nobody marked it seen at this clock.
 */
export function isSounding(alert: ClockAlertDto): boolean {
  return !alert.acknowledged && !alert.snoozedUntil && !alert.silencedAt && !alert.seenHere;
}

function soundFor(alerts: readonly ClockAlertDto[]): string | null {
  const loud = alerts.filter(isSounding);
  if (loud.length === 0) return null;
  if (loud.some((a) => a.severity === AlertRuleSeverity.Critical)) return "alarm-urgent";
  if (loud.some((a) => a.severity === AlertRuleSeverity.Warning)) return "alarm-default";
  return "alert";
}

export type ClockSoundStatus = "off" | "on" | "unavailable";

/**
 * The sound a public clock plays while it shows a loud alarm. It is off until a person turns it on
 * at the screen, because a browser plays audio only after a gesture on the page.
 */
export class ClockAlarmSound {
  status = $state<ClockSoundStatus>("off");
  private soundId: string | null = null;
  private generation = 0;
  private playing = false;

  /** Call in the handler of the click that turns the sound on. */
  async enable(): Promise<void> {
    let unlocked = false;
    try {
      unlocked = await unlockAlarmAudio();
    } catch (err) {
      console.warn("The clock could not start audio:", err);
    }
    this.status = unlocked ? "on" : "unavailable";
    this.apply();
  }

  disable(): void {
    this.status = "off";
    this.apply();
  }

  /** The alarms the clock shows now. */
  update(alerts: readonly ClockAlertDto[]): void {
    this.soundId = soundFor(alerts);
    this.apply();
  }

  stop(): void {
    this.soundId = null;
    this.status = "off";
    this.apply();
  }

  private apply(): void {
    const loud = this.status === "on" && this.soundId !== null;
    if (loud && !this.playing) {
      this.playing = true;
      void this.run(++this.generation);
    } else if (!loud && this.playing) {
      this.playing = false;
      this.generation++;
      stopAlarmSound();
    }
  }

  private async run(generation: number): Promise<void> {
    while (generation === this.generation && this.soundId) {
      try {
        await playAlarmSound(this.soundId, { preventSleep: false, vibrate: false });
      } catch (err) {
        console.warn("The clock alarm sound did not play:", err);
      }
      if (generation !== this.generation) return;
      await new Promise((resolve) => setTimeout(resolve, REPEAT_PAUSE_MS));
    }
  }
}
