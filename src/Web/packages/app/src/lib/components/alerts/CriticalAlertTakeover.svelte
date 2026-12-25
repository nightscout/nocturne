<script lang="ts">
  import { getTakeoverQueue } from "#lib/takeovers/takeover-queue.svelte.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import CircleAlert from "@lucide/svelte/icons/circle-alert";
  import BellOff from "@lucide/svelte/icons/bell-off";
  import Check from "@lucide/svelte/icons/check";
  import { trackAlarm } from "#lib/audio/alarm-sounds.js";
  import AlarmBanner from "#lib/components/settings/alarm-preview/AlarmBanner.svelte";
  import { AlarmUrgency } from "#lib/api/index.js";
  import { minutesText } from "#lib/utils/count-phrases.svelte.js";
  import { Now } from "#lib/hooks/now.svelte.js";
  import { formatDateTimeCompact, relativeAge, toDate } from "#lib/utils/formatting.js";
  import { focusHeading, heldModal } from "#lib/utils/held-modal.js";
  import { plural } from "#lib/utils/plural.js";
  import { SvelteSet } from "svelte/reactivity";
  import { pollHiddenWhile } from "./active-alerts-poll.svelte";
  import { createAlertActions, SNOOZE_MINUTES } from "./alert-actions.svelte";

  /**
   * Covers the app while a critical alert is outstanding and not snoozed. Only an action that the
   * server records clears it: acknowledge, mute, snooze, or Seen on a link without an account. It
   * also goes when the server closes the excursion. Warning and info alerts stay in the banner.
   *
   * It sounds until it goes or the person presses one of those actions. The press alone stops the
   * sound, so a server that cannot be reached leaves the screen up but not an alarm that nobody can
   * stop.
   */
  const actions = createAlertActions();
  const clock = new Now();

  const critical = $derived(
    actions.alerts.filter(
      (a) =>
        a.severity === "critical" && !a.snoozedUntil && !a.silencedAt && actions.isOutstanding(a)
    )
  );
  const current = $derived(critical[0]);
  const currentId = $derived(current?.id);

  let dialog = $state<HTMLDialogElement | null>(null);

  const alarm = trackAlarm();

  /** The alerts whose action was pressed, kept while they stay on this screen. */
  const answered = new SvelteSet<string>();

  function answer(action: () => Promise<void>) {
    if (currentId) answered.add(currentId);
    action().catch((err: unknown) => {
      console.error("The answer to a critical alert was not recorded", err);
    });
  }

  const notRecorded = $derived(
    currentId !== undefined && actions.busyId === null && answered.has(currentId)
  );

  $effect(() => {
    if (actions.busyId !== null) return;
    for (const id of answered) if (!critical.some((a) => a.id === id)) answered.delete(id);
  });

  // Keyed on the id, so the sound starts once for each new critical alert and not
  // on every poll. The browser can block audio until the page has had a click;
  // the screen still shows. Lowering stops only its own playback, so an in-app
  // alarm that took over the sound plays on, or comes back.
  $effect(() => {
    if (!currentId) {
      alarm.lower();
      return;
    }
    if (answered.has(currentId)) {
      alarm.renew(AlarmUrgency.Urgent);
      alarm.stopUpTo(AlarmUrgency.Urgent);
      return;
    }
    const playback = alarm.play(null, {
      urgency: AlarmUrgency.Urgent,
      untilStopped: true,
    });
    playback?.done.catch((err: unknown) => {
      console.warn("Critical alert sound did not play", err);
    });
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
        Nocturne could not record your answer. The sound is off on this screen, but the alert is
        still active. Try again.
      </p>
    {/if}

    <div class="flex w-full max-w-sm flex-col gap-3">
      {#if !actions.hasAccount}
        <Button
          size="xl"
          variant="secondary"
          onclick={() => answer(() => actions.seen(current.id ?? ""))}
          disabled={actions.busyId === current.id}
        >
          <Check />
          Seen
        </Button>
      {:else}
        <Button
          size="xl"
          variant="secondary"
          onclick={() => answer(() => actions.acknowledge(current.id ?? ""))}
          disabled={actions.busyId === current.id}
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
              onclick={() => answer(() => actions.snooze(current, minutes))}
              disabled={actions.busyId === current.id}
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
