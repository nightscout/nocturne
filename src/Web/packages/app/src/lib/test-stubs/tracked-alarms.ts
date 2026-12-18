import type { AlarmUrgency } from "#lib/api/index.js";
import type { AlarmPlayback, AlarmSoundOptions, TrackedAlarm } from "#lib/audio/alarm-sounds.js";
import { URGENCY_RANK } from "#lib/audio/alarm-urgency.js";

type Start = (soundId: string | null, options: AlarmSoundOptions) => AlarmPlayback | null;
type Vibrate = (
  options: Pick<AlarmSoundOptions, "urgency" | "vibrationPattern">
) => AlarmPlayback | null;

/**
 * A tracked alarm whose state a test reads and whose return a test calls. Lowering it stops the
 * last playback it started by that playback's own handle, unless `stopAll` came after. A start that
 * gives no playback was dropped, so the alarm waits.
 */
export interface FakeTrackedAlarm extends TrackedAlarm {
  readonly up: boolean;
  readonly urgency: AlarmUrgency | null;
  /** Brings the alarm back as the channel would: its `onReturn`, else its last start again. */
  comeBack(): void;
}

/**
 * `trackAlarm` and `isOutrankedByAlarm` for a test that mocks `#lib/audio/alarm-sounds.js`. A play
 * or vibration goes through the test's own `startAlarmSound` and `vibrateAlarm`, so a test that
 * counts those calls still sees every one. It does not decide which alarm comes back: the channel's
 * own tests pin that, and a test here calls `comeBack` on the alarm the channel would pick.
 */
export function fakeTrackedAlarms(start: Start, vibrate: Vibrate = () => null) {
  const alarms: FakeTrackedAlarm[] = [];
  const forgets: (() => void)[] = [];

  function trackAlarm(onReturn?: () => void): FakeTrackedAlarm {
    let up = false;
    let urgency: AlarmUrgency | null = null;
    let waiting = false;
    let replay: (() => void) | null = null;
    let current: AlarmPlayback | null = null;
    const raise = (to: AlarmUrgency) => {
      up = true;
      urgency = to;
    };
    const take = (to: AlarmUrgency, playback: AlarmPlayback | null, again: () => void) => {
      raise(to);
      replay = again;
      waiting = playback === null;
      if (playback) current = playback;
      return playback;
    };
    const alarm: FakeTrackedAlarm = {
      show: raise,
      renew: (to) => {
        raise(to);
        waiting = false;
        replay = null;
      },
      wait: (to) => {
        raise(to);
        waiting = true;
      },
      play: (soundId, options) =>
        take(options.urgency, start(soundId, options), () => alarm.play(soundId, options)),
      vibrate: (options) => take(options.urgency, vibrate(options), () => alarm.vibrate(options)),
      stopUpTo: (to) => current?.stopUpTo(to),
      lower: () => {
        if (!up) return;
        up = false;
        waiting = false;
        current?.stop();
        current = null;
      },
      comeBack: () => {
        waiting = false;
        (onReturn ?? replay)?.();
      },
      get up() {
        return up;
      },
      get urgency() {
        return urgency;
      },
      get waiting() {
        return waiting;
      },
    };
    alarms.push(alarm);
    forgets.push(() => (current = null));
    return alarm;
  }

  function isOutrankedByAlarm(than: AlarmUrgency): boolean {
    return alarms.some(
      (alarm) =>
        alarm.up && alarm.urgency !== null && URGENCY_RANK[alarm.urgency] > URGENCY_RANK[than]
    );
  }

  /** What the test's `stopAlarmSound` calls: after it, lowering an alarm stops no playback. */
  function stopAll(): void {
    for (const forget of forgets) forget();
  }

  return { alarms, trackAlarm, isOutrankedByAlarm, stopAll };
}
