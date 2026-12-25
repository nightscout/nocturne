import { untrack } from "svelte";
import { AlarmUrgency } from "#lib/api/index.js";
import { isOutrankedByAlarm, trackAlarm } from "#lib/audio/alarm-sounds.js";
import { readRuleAlertSound } from "#lib/audio/profile-alarm.js";
import { createAlertActions } from "./alert-actions.svelte";
import { rememberedIds } from "./remembered-ids.svelte";

/**
 * Warning alerts that had their one sound in this tab. Kept for the tab, not the browser: a tab
 * whose audio the browser blocks must not take the sound from another one.
 */
const sounded = rememberedIds("nocturne:alerts-sounded", () => sessionStorage);

/**
 * Sounds each warning alert once in this tab, as {@link readRuleAlertSound} gives it; the critical
 * takeover sounds the critical ones. While a more urgent alarm is up the sound waits, and it is
 * dropped when its alert goes first. A viewer without an account hears none: they have no switch
 * that turns it off. Call once, during component initialisation.
 */
export function soundWarningAlerts(): void {
  const actions = createAlertActions();
  const alarm = trackAlarm(() => void start());
  /** The alerts the current sound is for, whether it plays or waits. */
  let current: string[] = [];
  let sequence = 0;

  const alarming = $derived(
    actions.hasAccount
      ? actions.alerts
          .filter((a) => a.severity === "warning" && actions.isAlarming(a))
          .flatMap((a) => a.id ?? [])
      : []
  );

  function stop() {
    sequence++;
    current = [];
    alarm.lower();
  }

  async function start(): Promise<void> {
    const run = ++sequence;
    if (isOutrankedByAlarm(AlarmUrgency.Warning)) {
      alarm.wait(AlarmUrgency.Warning);
      return;
    }
    const play = await readRuleAlertSound(AlarmUrgency.Warning, true);
    if (run !== sequence) return;
    if (isOutrankedByAlarm(AlarmUrgency.Warning)) {
      alarm.wait(AlarmUrgency.Warning);
      return;
    }
    if (!play) {
      // Not heard, so the next poll that still lists the alerts tries again.
      stop();
      return;
    }
    const playback = play(alarm);
    if (!playback && alarm.waiting) return;
    sounded.add(...current);
    try {
      await playback?.done;
    } catch (err) {
      console.warn("Warning alert sound did not play", err);
    }
    // An alarm that cut the sound off left it waiting, so it comes back after that alarm.
    if (run === sequence && !alarm.waiting) stop();
  }

  $effect(() => {
    const ids = alarming;
    untrack(() => {
      const fresh = ids.filter((id) => !sounded.has(id) && !current.includes(id));
      const left = current.filter((id) => ids.includes(id));
      if (fresh.length > 0) {
        current = [...left, ...fresh];
        void start();
      } else if (current.length > 0 && left.length === 0) {
        stop();
      } else {
        current = left;
      }
    });
  });
  $effect(() => stop);
}
