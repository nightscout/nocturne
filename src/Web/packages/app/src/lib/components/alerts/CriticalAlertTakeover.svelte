<script lang="ts">
  import { untrack } from "svelte";
  import { getTakeoverQueue } from "#lib/takeovers/takeover-queue.svelte.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import CircleAlert from "@lucide/svelte/icons/circle-alert";
  import BellOff from "@lucide/svelte/icons/bell-off";
  import Check from "@lucide/svelte/icons/check";
  import { stopAlarmSound, trackAlarm } from "#lib/audio/alarm-sounds.js";
  import {
    playUnreadAlarm,
    readRuleAlertSound,
    type RuleAlertSound,
  } from "#lib/audio/profile-alarm.js";
  import AlarmBanner from "#lib/components/settings/alarm-preview/AlarmBanner.svelte";
  import { AlarmUrgency, type ActiveExcursionResponse } from "#lib/api/index.js";
  import { minutesText } from "#lib/utils/count-phrases.svelte.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { formatDateTimeCompact, relativeAge, toDate } from "#lib/utils/formatting.js";
  import { focusHeading, heldModal } from "#lib/utils/held-modal.js";
  import { plural } from "#lib/utils/plural.js";
  import { SvelteMap } from "svelte/reactivity";
  import { pollHiddenWhile } from "./active-alerts-poll.svelte";
  import { createAlertActions, SNOOZE_MINUTES } from "./alert-actions.svelte";

  /**
   * Covers the app while a critical alert is outstanding and not snoozed. Only an action that the
   * server records clears it: acknowledge, mute, snooze, or Seen on a link without an account. It
   * also goes when the server closes the excursion. Warning and info alerts stay in the banner.
   *
   * It sounds until it goes or the person presses one of those actions. The press alone stops the
   * sound of this page, so an alarm can be stopped while the server cannot be reached. The screen
   * then stays up, and the sound comes back after {@link QUIET_MINUTES}.
   */
  const actions = createAlertActions();
  const clock = new Now();

  const critical = $derived(
    actions.alerts.filter((a) => a.severity === "critical" && actions.isAlarming(a))
  );

  const QUIET_MINUTES = 5;

  /**
   * How long a press waits for the server with the buttons off. After it the answer counts as not
   * recorded, so a request that hangs cannot keep a person from an alarm that sounds.
   */
  const ANSWER_DEADLINE_MS = 10_000;
  let overdue = $state(false);
  let deadline: ReturnType<typeof setTimeout> | undefined;
  const pending = $derived(actions.busyId !== null && !overdue);

  /** The alerts whose action was pressed and that are still here, each with the end of its quiet. */
  const answered = new SvelteMap<string, ReturnType<typeof setTimeout>>();

  // An alert nobody answered shows and sounds before one whose answer was not recorded.
  const current = $derived(critical.find((a) => !answered.has(a.id ?? "")) ?? critical[0]);
  const currentId = $derived(current?.id);

  let dialog = $state<HTMLDialogElement | null>(null);

  const alarm = trackAlarm();

  function forget(id: string) {
    clearTimeout(answered.get(id));
    answered.delete(id);
  }

  function answer(
    alert: ActiveExcursionResponse,
    action: (alert: ActiveExcursionResponse) => Promise<void>
  ) {
    const id = alert.id ?? "";
    clearTimeout(answered.get(id));
    answered.set(
      id,
      setTimeout(() => answered.delete(id), QUIET_MINUTES * 60_000)
    );
    overdue = false;
    clearTimeout(deadline);
    deadline = setTimeout(() => (overdue = true), ANSWER_DEADLINE_MS);
    stopAlarmSound();
    action(alert).catch((err: unknown) => {
      console.error("The answer to a critical alert was not recorded", err);
    });
  }

  $effect(() => {
    if (actions.busyId !== null) return;
    for (const id of answered.keys()) if (!critical.some((a) => a.id === id)) forget(id);
  });
  $effect(() => () => {
    clearTimeout(deadline);
    for (const timer of answered.values()) clearTimeout(timer);
  });

  const notRecorded = $derived(currentId !== undefined && !pending && answered.has(currentId));

  /**
   * The last answer the server gave, with its alert. When that alert returns after its quiet and
   * the read fails, it sounds, or stays silent, as answered. Any other alert whose read fails
   * sounds.
   */
  let answeredSound: { id: string; play: RuleAlertSound } | undefined;

  // Keyed on the id, so the sound starts once for each new critical alert and not
  // on every poll. The browser can block audio until the page has had a click;
  // the screen still shows, as it does when the profile's sound is off. Lowering
  // stops only its own playback, so an in-app alarm that took over the sound
  // plays on, or comes back.
  $effect(() => {
    if (!currentId) {
      alarm.lower();
      return;
    }
    if (answered.has(currentId)) {
      // An alarm this screen covers stays silent, as nobody can reach its buttons. One that took the
      // sound from this alert is on top of it and plays on.
      if (!alarm.waiting) stopAlarmSound();
      alarm.renew(AlarmUrgency.Urgent);
      return;
    }
    let shown = true;
    const id = currentId;
    const hasAccount = untrack(() => actions.hasAccount);
    alarm.renew(AlarmUrgency.Urgent);
    void readRuleAlertSound(AlarmUrgency.Urgent, hasAccount).then((play) => {
      if (!shown) return;
      if (play) answeredSound = { id, play };
      else if (answeredSound?.id === id) play = answeredSound.play;
      const playback = play ? play(alarm) : playUnreadAlarm(alarm, AlarmUrgency.Urgent);
      // The alert this one replaced may still sound.
      if (!playback) alarm.stopUpTo(AlarmUrgency.Urgent);
      playback?.done.catch((err: unknown) => {
        console.warn("Critical alert sound did not play", err);
      });
    });
    return () => {
      shown = false;
    };
  });
  $effect(() => () => alarm.lower());
  pollHiddenWhile(() => currentId !== undefined);

  // A new alert can replace the one shown without the dialog closing.
  $effect(() => {
    if (currentId && dialog) focusHeading(dialog);
  });

  const takeovers = getTakeoverQueue();
  $effect(() => {
    if (currentId) return takeovers?.hold("critical-alert");
  });
</script>

{#if current}
  <dialog
    bind:this={dialog}
    {@attach heldModal}
    oncancel={(e) => e.preventDefault()}
    role="alertdialog"
    aria-labelledby="critical-alert-title"
    aria-describedby="critical-alert-time"
    class="m-0 hidden open:flex h-dvh max-h-none w-screen max-w-none flex-col items-center justify-center gap-8 border-0 bg-status-critical p-6 text-white print:hidden"
  >
    <div class="flex flex-col items-center gap-3 text-center">
      <CircleAlert class="h-16 w-16" />
      <span class="text-sm font-semibold uppercase tracking-widest">Critical alert</span>
      <h2
        id="critical-alert-title"
        tabindex="-1"
        class="text-4xl font-black tracking-tight outline-none sm:text-6xl"
      >
        {current.ruleName || "Alert"}
      </h2>
      <span
        id="critical-alert-time"
        class="text-lg opacity-90"
        title={toDate(current.startedAt) ? formatDateTimeCompact(current.startedAt) : undefined}
      >
        {relativeAge(current.startedAt, { now: clock.current, fallback: "Unknown" })}
      </span>
      {#if critical.length > 1}
        <span class="text-sm opacity-90">
          {plural(critical.length - 1, ["# more critical alert", "# more critical alerts"])}
        </span>
      {/if}
    </div>

    <AlarmBanner />

    {#if notRecorded}
      <p role="alert" class="max-w-sm text-center font-semibold">
        Nocturne could not record your answer. The alert is still active. The sound is off on this
        screen for {minutesText(QUIET_MINUTES)}. Try again.
      </p>
    {/if}

    <div class="flex w-full max-w-sm flex-col gap-3">
      {#if !actions.hasAccount}
        <Button
          size="xl"
          variant="secondary"
          onclick={() => answer(current, (alert) => actions.seen(alert.id ?? ""))}
          disabled={pending}
        >
          <Check />
          Seen
        </Button>
      {:else}
        <Button
          size="xl"
          variant="secondary"
          onclick={() => answer(current, (alert) => actions.acknowledge(alert.id ?? ""))}
          disabled={pending}
        >
          {#if current.acknowledgesForEveryone}
            <Check />
            Acknowledge
          {:else}
            <BellOff />
            Mute for me
          {/if}
        </Button>
      {/if}

      {#if actions.snoozableInstance(current)}
        <span class="mt-2 text-center text-sm font-semibold uppercase tracking-widest opacity-90">
          Snooze
        </span>
        <div class="grid grid-cols-4 gap-2" role="group" aria-label="Snooze">
          {#each SNOOZE_MINUTES as minutes (minutes)}
            <Button
              variant="overlay"
              size="lg"
              onclick={() => answer(current, (alert) => actions.snooze(alert, minutes))}
              disabled={pending}
              aria-label="Snooze for {minutesText(minutes)}"
            >
              {minutes}m
            </Button>
          {/each}
        </div>
      {/if}
    </div>
  </dialog>
{/if}
