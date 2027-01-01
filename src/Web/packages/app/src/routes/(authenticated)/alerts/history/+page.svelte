<script lang="ts">
  import { goto } from "$app/navigation";
  import { resolve } from "$app/paths";
  import { getAlertHistory } from "#lib/api/generated/alerts.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import type { HistoryExcursionResponse } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Card, CardContent, CardHeader, CardTitle } from "#lib/components/ui/card/index.js";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import HistoryIcon from "@lucide/svelte/icons/history";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { formatElapsedDuration } from "#lib/utils/duration.svelte.js";
  import { formatDateTimeCompact } from "#lib/utils/formatting.js";
  import { severity } from "#lib/components/alerts/severity.js";
  import { severityLabel } from "#lib/components/alerts/severityLabel.svelte.js";
  import AlertFallbacks from "#lib/components/alerts/AlertFallbacks.svelte";
  import AlertMetBy from "#lib/components/alerts/AlertMetBy.svelte";
  import AlertTimeline from "#lib/components/alerts/AlertTimeline.svelte";
  import HoldBackHistoryCard from "#lib/components/alerts/HoldBackHistoryCard.svelte";

  let page = $state(1);
  const historyQuery = $derived(getAlertHistory({ page, pageSize: 25 }));
</script>

<svelte:head>
  <title>Alert history · Nocturne</title>
</svelte:head>

<div class="@container container mx-auto max-w-4xl p-3 @md:p-6 space-y-6">
  <div class="flex items-center gap-2">
    <Button
      type="button"
      variant="ghost"
      size="icon"
      onclick={() => goto(resolve("alerts"))}
      aria-label="Back to alerts"
    >
      <ArrowLeft class="h-4 w-4" />
    </Button>
    <div>
      <h1 class="text-2xl font-bold tracking-tight flex items-center gap-2">
        <HistoryIcon class="h-5 w-5" /> Alert history
      </h1>
      <p class="text-sm text-muted-foreground">
        Every real fire from this tenant. Test fires are not shown.
      </p>
    </div>
  </div>

  <svelte:boundary>
    {#snippet pending()}
      <Card>
        <CardHeader>
          <CardTitle class="text-base">Recent fires</CardTitle>
        </CardHeader>
        <CardContent>
          <div class="flex items-center justify-center py-8 text-muted-foreground">
            <Loader2 class="h-5 w-5 animate-spin" />
          </div>
        </CardContent>
      </Card>
    {/snippet}

    {#snippet failed(error)}
      <div
        class="rounded-md border border-destructive/40 bg-destructive/5 p-3 text-sm text-destructive"
      >
        {remoteErrorMessage(error, "Failed to load history")}
      </div>
    {/snippet}

    {@const history = await historyQuery}

    <Card>
      <CardHeader>
        <CardTitle class="text-base">
          Recent fires
          {#if history?.totalCount}
            <span class="text-sm font-normal text-muted-foreground">
              ({history.totalCount} total)
            </span>
          {/if}
        </CardTitle>
      </CardHeader>
      <CardContent>
        {#if !history || (history.items ?? []).length === 0}
          <EmptyState art="clock" variant="outline" title="No alert history yet" />
        {:else}
          <div class="space-y-2">
            {#each history.items ?? [] as h (h.id)}
              {@render historyRow(h)}
            {/each}
          </div>

          {#if (history.totalPages ?? 1) > 1}
            <div class="mt-4 flex items-center justify-between">
              <Button
                type="button"
                variant="outline"
                size="sm"
                disabled={page <= 1}
                onclick={() => (page = page - 1)}
              >
                Previous
              </Button>

              <span class="text-xs text-muted-foreground tabular-nums">
                Page {page} of {history.totalPages}
              </span>

              <Button
                type="button"
                variant="outline"
                size="sm"
                disabled={page >= (history.totalPages ?? 1)}
                onclick={() => (page = page + 1)}
              >
                Next
              </Button>
            </div>
          {/if}
        {/if}
      </CardContent>
    </Card>
  </svelte:boundary>

  <HoldBackHistoryCard />
</div>

<!-- Inline row snippet — defined after the markup so the {@render} above sees
     it via Svelte's snippet hoisting. Kept private to this route since it's
     only used here. -->
{#snippet historyRow(h: HistoryExcursionResponse)}
  <div class="flex items-center gap-3 rounded-md border bg-background px-3 py-2">
    <div class="min-w-0 flex-1">
      <div class="flex items-center gap-2">
        <span
          class="h-2 w-2 shrink-0 rounded-full color-key {severity(h.severity, 'dot')}"
          aria-hidden="true"
        ></span>
        <span class="text-sm font-semibold truncate">{h.ruleName ?? "Alert"}</span>
        <!-- Named as well as coloured, so history reads the same to a screen
             reader as it does on screen. -->
        <Badge variant="outline" size="sm" class="shrink-0">
          {severityLabel(h.severity)}
        </Badge>
        {#if h.acknowledgedAt}
          <Badge variant="secondary" size="sm">Acknowledged</Badge>
        {/if}
      </div>
      <div class="text-xs text-muted-foreground">
        {formatDateTimeCompact(h.startedAt) || "—"}{#if h.endedAt}
          → {formatDateTimeCompact(h.endedAt) || "—"}
        {/if}
        · {formatElapsedDuration(h.startedAt, h.endedAt, "—")}
      </div>
      <AlertMetBy points={h.metBy} />
      <AlertTimeline
        timeline={h.timeline}
        startedAt={h.startedAt}
        endedAt={h.endedAt}
        class="mt-1"
      />
      <AlertFallbacks
        fallbacks={h.fallbacks}
        startedAt={h.startedAt}
        endedAt={h.endedAt}
        class="mt-1"
      />
    </div>
  </div>
{/snippet}
