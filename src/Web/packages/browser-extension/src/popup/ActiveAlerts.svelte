<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import { relativeAge } from "@nocturne/ui/relative-time";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import BellOff from "@lucide/svelte/icons/bell-off";
  import Check from "@lucide/svelte/icons/check";
  import { AlertAcknowledgementOutcome, type ActiveExcursionResponse } from "@nocturne/api-client";
  import { severity } from "@nocturne/app/components/alerts/severity.ts";
  import { severityLabel } from "@nocturne/app/components/alerts/severityLabel.svelte.ts";
  import { conditionLabel } from "@nocturne/app/components/alerts/conditionLabel.svelte.ts";
  import type { Nocturne } from "../lib/api";
  import { describeError } from "../lib/errors";

  let {
    alerts,
    api,
    now,
    onChange,
  }: {
    alerts: ActiveExcursionResponse[];
    api: Nocturne;
    now: number;
    onChange: () => void;
  } = $props();

  let busyId = $state<string | null>(null);
  let outcomes = $state<Record<string, AlertAcknowledgementOutcome | undefined>>({});
  let error = $state<string | null>(null);

  const isDone = (id: string) =>
    outcomes[id] !== undefined && outcomes[id] !== AlertAcknowledgementOutcome.SentAgain;

  // The same rows the app's alert banner lists: an alert the caller acknowledged or muted is done.
  const outstanding = $derived(
    alerts.filter((a) => a.id && !a.acknowledgedAt && !a.mutedByCaller && !isDone(a.id))
  );

  const OUTCOME_TEXT: Record<AlertAcknowledgementOutcome, string> = {
    [AlertAcknowledgementOutcome.Acknowledged]: "Acknowledged for everyone.",
    [AlertAcknowledgementOutcome.Muted]: "Muted for you. Others still get this alert.",
    [AlertAcknowledgementOutcome.Closed]: "This alert had already ended.",
    [AlertAcknowledgementOutcome.SentAgain]: "This alert was sent again. Answer it again.",
  };

  const lastOutcome = $derived(
    Object.values(outcomes).findLast((outcome) => outcome !== undefined)
  );

  async function acknowledge(alert: ActiveExcursionResponse) {
    if (!alert.id) return;
    busyId = alert.id;
    error = null;
    try {
      // The server records who acknowledged from the credential.
      const response = await api.alerts.acknowledgeExcursion(alert.id, {});
      outcomes[alert.id] = response.outcome ?? AlertAcknowledgementOutcome.Acknowledged;
      onChange();
    } catch (e) {
      error = describeError(e);
    } finally {
      busyId = null;
    }
  }
</script>

{#if outstanding.length > 0 || lastOutcome || error}
  <section aria-label="Active alerts" class="border-b">
    {#each outstanding as alert (alert.id)}
      <div
        class="flex flex-col gap-2 border-b px-3 py-2 last:border-b-0 {severity(
          alert.severity,
          'strip'
        )}"
      >
        <div class="flex min-w-0 items-start gap-2">
          <AlertTriangle class="mt-0.5 h-4 w-4 shrink-0" />
          <div class="min-w-0 flex-1">
            <span class="text-2xs font-semibold uppercase tracking-wider">
              {severityLabel(alert.severity)}
            </span>
            <span class="text-sm font-medium">{alert.ruleName ?? "Alert"}</span>
            <p class="text-xs text-muted-foreground">
              {conditionLabel(alert.conditionType)} ·
              {relativeAge(alert.startedAt, navigator.language, { now })}
            </p>
            {#if alert.snoozedUntil}
              <p class="inline-flex items-center gap-1 text-xs text-muted-foreground">
                <BellOff class="h-3 w-3" /> Snoozed
              </p>
            {/if}
          </div>
        </div>
        <div class="ml-6">
          <Button
            variant="outline"
            size="xs"
            onclick={() => acknowledge(alert)}
            disabled={busyId === alert.id}
          >
            {#if alert.acknowledgesForEveryone}
              <Check class="mr-1 h-3 w-3" />
              Acknowledge
            {:else}
              <BellOff class="mr-1 h-3 w-3" />
              Mute for me
            {/if}
          </Button>
        </div>
      </div>
    {/each}
    {#if lastOutcome}
      <p class="px-3 py-2 text-xs text-muted-foreground" role="status">
        {OUTCOME_TEXT[lastOutcome]}
      </p>
    {/if}
    {#if error}
      <p class="px-3 py-2 text-xs text-destructive" role="alert">{error}</p>
    {/if}
  </section>
{/if}
