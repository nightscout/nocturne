<script lang="ts">
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import BellOff from "@lucide/svelte/icons/bell-off";
  import Check from "@lucide/svelte/icons/check";
  import Eye from "@lucide/svelte/icons/eye";
  import { Button } from "#lib/components/ui/button/index.js";
  import HoldButton from "./HoldButton.svelte";
  import { ClockSnoozeRefusal, type ClockAlertDto } from "#lib/api/index.js";
  import { severity } from "#lib/components/alerts/severity.js";
  import { severityLabel } from "#lib/components/alerts/severityLabel.svelte.js";
  import { createMessageTimer } from "#lib/hooks/message-timer.svelte.js";
  import { minutesText } from "#lib/utils/count-phrases.svelte.js";
  import { formatDateTimeCompact, relativeAge, toDate } from "#lib/utils/formatting.js";

  interface Props {
    alerts: ClockAlertDto[];
    /** Reactive clock so the relative time ages while the band is on screen. */
    now: number;
    /** Records that someone here saw the alarm; absent when the face's owner did not allow it. */
    onSeen?: (excursionId: string) => Promise<void>;
    /** Acknowledges the alarm for everyone; the band offers it only where the alert says it may. */
    onAcknowledge?: (excursionId: string) => Promise<boolean>;
    /** Snoozes the alarm for everyone; the band offers it only where the alert says it may. */
    onSnooze?: (excursionId: string, minutes: number) => Promise<boolean>;
    /** How long a press must last before an acknowledge or a snooze is made. */
    holdMs?: number;
  }

  let { alerts, now, onSeen, onAcknowledge, onSnooze, holdMs }: Props = $props();

  let recording = $state<string | null>(null);
  let acting = $state<string | null>(null);
  let notice = $state<{ id: string; text: string } | null>(null);
  const noticeTimer = createMessageTimer(8000, () => (notice = null));

  async function act(id: string, action: () => Promise<boolean>, done: string) {
    acting = id;
    try {
      const ok = await action();
      show(id, ok ? done : "The clock did not do this. Try again.");
    } finally {
      acting = null;
    }
  }

  function snooze(id: string, minutes: number) {
    const handler = onSnooze;
    if (!handler) return;
    return act(
      id,
      () => handler(id, minutes),
      `Snoozed for all people for ${minutesText(minutes)}.`
    );
  }

  function acknowledge(id: string) {
    const handler = onAcknowledge;
    if (!handler) return;
    return act(id, () => handler(id), "Acknowledged for all people.");
  }

  function show(id: string, text: string) {
    notice = { id, text };
    noticeTimer.restart();
  }

  async function seen(id: string) {
    if (!onSeen) return;
    recording = id;
    try {
      await onSeen(id);
    } finally {
      recording = null;
    }
  }
</script>

{#if alerts.length > 0}
  <div class="fixed inset-x-0 top-0 z-40 space-y-1 p-3">
    {#each alerts as alert (alert.id)}
      <div
        class="mx-auto flex max-w-3xl flex-wrap items-center gap-3 rounded-lg border bg-black/80 px-4 py-3 {severity(
          alert.severity,
          'strip'
        )}"
      >
        <AlertTriangle class="size-6 shrink-0" />
        <div class="min-w-0 flex-1">
          <!-- The age stays outside: a change of text in here is announced again. -->
          <div role="alert">
            <div class="text-xs font-semibold uppercase tracking-wider">
              {severityLabel(alert.severity)}
            </div>
            <div class="truncate text-xl font-medium">
              {alert.ruleName || "Alert"}
            </div>
          </div>
          <div
            class="text-sm text-white/70"
            title={toDate(alert.startedAt) ? formatDateTimeCompact(alert.startedAt) : undefined}
          >
            {relativeAge(alert.startedAt, { now, fallback: "Unknown" })}
          </div>
        </div>
        {#if (onAcknowledge && alert.canAcknowledge) || (onSnooze && alert.snoozeMinutes)}
          <div class="flex flex-wrap items-center gap-2">
            {#if onSnooze && alert.snoozeMinutes}
              {@const minutes = alert.snoozeMinutes}
              <HoldButton
                label={`Hold to snooze for ${minutesText(minutes)}`}
                {holdMs}
                disabled={acting === alert.id}
                onHeld={() => snooze(alert.id ?? "", minutes)}
              >
                {#snippet icon()}<BellOff class="size-4" />{/snippet}
              </HoldButton>
            {/if}
            {#if onAcknowledge && alert.canAcknowledge}
              <HoldButton
                label="Hold to acknowledge"
                {holdMs}
                disabled={acting === alert.id}
                onHeld={() => acknowledge(alert.id ?? "")}
              >
                {#snippet icon()}<Check class="size-4" />{/snippet}
              </HoldButton>
            {/if}
          </div>
        {/if}
        {#if onSeen && !alert.seenHere}
          <Button
            variant="overlay"
            size="sm"
            disabled={recording === alert.id}
            onclick={() => seen(alert.id ?? "")}
          >
            <Eye class="size-4" />
            Seen
          </Button>
        {:else if alert.seenHere}
          <span class="inline-flex items-center gap-1 text-sm text-white/70">
            <Eye class="size-4" />
            Seen here
          </span>
        {:else if alert.acknowledged}
          <span class="inline-flex items-center gap-1 text-sm text-white/70">
            <Check class="size-4" />
            Acknowledged
          </span>
        {:else if alert.snoozedUntil}
          <span class="inline-flex items-center gap-1 text-sm text-white/70">
            <BellOff class="size-4" />
            Snoozed
          </span>
        {:else if alert.silencedAt}
          <span
            class="inline-flex items-center gap-1 text-sm text-white/70"
            data-testid="clock-alert-silent"
          >
            <BellOff class="size-4" />
            Silent
          </span>
        {/if}
        {#if onSnooze && alert.snoozeRefused === ClockSnoozeRefusal.Urgent}
          <p class="w-full text-sm text-white/70" data-testid="clock-alert-no-snooze">
            You cannot snooze an urgent alert from a clock.
          </p>
        {:else if onSnooze && alert.snoozeRefused === ClockSnoozeRefusal.LimitReached}
          <p class="w-full text-sm text-white/70" data-testid="clock-alert-no-snooze">
            This alert was snoozed the most times it allows.
          </p>
        {/if}
        {#if notice && notice.id === alert.id}
          <p class="w-full text-sm font-medium" role="status">{notice.text}</p>
        {/if}
      </div>
    {/each}
  </div>
{/if}
