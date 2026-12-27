<script lang="ts">
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Item } from "#lib/components/ui/item/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Download from "@lucide/svelte/icons/download";
  import CheckCircle from "@lucide/svelte/icons/circle-check-big";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import { EmptyState, SkippedRecordsNote } from "#lib/components/shared/index.js";
  import { SyncPhase, type SyncResult } from "@nocturne/api-client";
  import type { SyncProgressEvent } from "#lib/websocket/types.js";
  import { formatSyncMessage } from "#lib/utils/sync-messages.svelte.js";
  import { untrack } from "svelte";
  import { plural } from "#lib/utils/plural.js";
  import { syncReasonText } from "#lib/connectors/connector-sync-reason.svelte.js";
  import SyncedTotal from "./SyncedTotal.svelte";
  import TypesNotPermittedNote from "./TypesNotPermittedNote.svelte";

  interface Props {
    open: boolean;
    isManualSyncing: boolean;
    manualSyncResults: Record<string, SyncResult> | null;
    /**
     * Why a call failed before the server returned a result, by connector id: the sentence for a
     * refused request, which the result itself cannot carry.
     */
    manualSyncRefusals?: Record<string, string>;
    /** The connectors the person started: one for a single sync, each enabled one for sync all. */
    connectorIds: string[];
    /** Live progress by connector id. Only the ids in `connectorIds` are shown. */
    syncProgressByConnector: Record<string, SyncProgressEvent>;
    /**
     * The progress map as it was when the run started. A new object marks a new run; an event still
     * the same object as its entry here is from an earlier run and is not shown.
     */
    progressAtStart?: Record<string, SyncProgressEvent>;
    /** Connector names by id, for the results. An id with no name shows as the id. */
    connectorNames?: Record<string, string | undefined>;
  }

  let {
    open = $bindable(false),
    isManualSyncing = false,
    manualSyncResults = null,
    manualSyncRefusals = {},
    connectorIds = [],
    syncProgressByConnector = {},
    progressAtStart = {},
    connectorNames = {},
  }: Props = $props();

  let latestByConnector = $state.raw<Record<string, SyncProgressEvent>>({});
  let currentRun: Record<string, SyncProgressEvent> | undefined;

  $effect(() => {
    const atStart = progressAtStart;
    const events = connectorIds.flatMap((id) => {
      const event = syncProgressByConnector[id];
      return event?.messageType && event !== atStart[id] ? [[id, event] as const] : [];
    });
    untrack(() => {
      const base = currentRun === atStart ? latestByConnector : {};
      currentRun = atStart;
      if (events.length === 0 && base === latestByConnector) return;
      latestByConnector = { ...base, ...Object.fromEntries(events) };
    });
  });

  const connectorResults = $derived(Object.entries(manualSyncResults ?? {}));
  const totalConnectors = $derived(connectorResults.length);
  const successfulConnectors = $derived(
    connectorResults.filter(([, result]) => result.success).length
  );
  const failedConnectors = $derived(totalConnectors - successfulConnectors);

  /** A batch sync can partly succeed, so the outcome comes from the per-connector counts. */
  const outcome = $derived.by(() => {
    if (!manualSyncResults) return null;
    if (totalConnectors === 0) return "nothing-to-sync";
    if (successfulConnectors === 0) return "all-failed";
    if (successfulConnectors < totalConnectors) return "partial";
    return "all-succeeded";
  });
</script>

<Dialog.Root bind:open>
  <Dialog.Content class="max-w-2xl max-h-[80vh] overflow-y-auto">
    <Dialog.Header>
      <Dialog.Title class="flex items-center gap-2">
        <Download class="h-5 w-5" />
        {#if isManualSyncing}
          Syncing connectors
        {:else}
          Sync results
        {/if}
      </Dialog.Title>
      <Dialog.Description>Progress and results of the connectors you started</Dialog.Description>
    </Dialog.Header>

    <div class="space-y-4 py-4">
      {#if isManualSyncing}
        <ul class="space-y-2" aria-label="Sync progress">
          {#each connectorIds as id (id)}
            {@const event = latestByConnector[id]}
            <li class="flex items-center gap-3 text-sm">
              {#if event?.phase === SyncPhase.Completed}
                <CheckCircle class="h-4 w-4 shrink-0 text-success" />
              {:else if event?.phase === SyncPhase.Failed}
                <AlertCircle class="h-4 w-4 shrink-0 text-destructive" />
              {:else if event}
                <Loader2 class="h-4 w-4 shrink-0 animate-spin text-primary" />
              {:else}
                <Loader2 class="h-4 w-4 shrink-0 text-muted-foreground" />
              {/if}
              <span class="font-medium">{connectorNames[id] ?? id}</span>
              <span class="text-muted-foreground">
                {event?.messageType
                  ? formatSyncMessage(event.messageType, event.messageParams)
                  : "Waiting..."}
              </span>
            </li>
          {/each}
        </ul>
      {:else if manualSyncResults}
        {@const counts = `${successfulConnectors} of ${plural(totalConnectors, ["# connector", "# connectors"])} synced`}
        {#if outcome === "all-succeeded"}
          <div class="rounded-lg border border-success/30 bg-success/10 p-4">
            <div class="flex items-center gap-2 text-success">
              <CheckCircle class="h-5 w-5" />
              <span class="font-medium">Sync completed</span>
            </div>
            <p class="text-sm text-success mt-1">
              {counts}
            </p>
          </div>
        {:else if outcome === "partial"}
          <div class="rounded-lg border border-warning/30 bg-warning/10 p-4">
            <div class="flex items-center gap-2 text-warning">
              <AlertCircle class="h-5 w-5" />
              <span class="font-medium">Sync finished with {failedConnectors} failed</span>
            </div>
            <p class="text-sm text-warning mt-1">
              {counts}
            </p>
          </div>
        {:else if outcome === "nothing-to-sync"}
          <EmptyState
            art="plug"
            size="compact"
            title="Nothing to sync"
            body="No enabled connectors were found."
          />
        {:else}
          <div class="rounded-lg border border-destructive/30 bg-destructive/10 p-4">
            <div class="flex items-center gap-2 text-destructive">
              <AlertCircle class="h-5 w-5" />
              <span class="font-medium">Sync failed</span>
            </div>
            <p class="text-sm text-destructive mt-1">
              {counts}
            </p>
          </div>
        {/if}

        {#if connectorResults.length > 0}
          <div class="space-y-3">
            <h4 class="font-medium text-sm">Connector results</h4>
            <div class="space-y-2">
              {#each connectorResults as [connectorId, result] (connectorId)}
                <Item variant={result.success ? "success" : "destructive"} class="justify-between">
                  <div class="flex items-center gap-3">
                    {#if result.success}
                      <CheckCircle class="h-4 w-4 text-success" />
                    {:else}
                      <AlertCircle class="h-4 w-4 text-destructive" />
                    {/if}
                    <div>
                      <p class="font-medium text-sm">
                        {connectorNames[connectorId] ?? connectorId}
                      </p>
                      {#if !result.success}
                        <p class="text-xs text-muted-foreground">
                          {manualSyncRefusals[connectorId] ??
                            syncReasonText(result.reason, result.sourceEnd, result.failedRead)}
                        </p>
                      {/if}
                      <SyncedTotal
                        items={result.itemsSynced}
                        class="text-xs text-muted-foreground"
                      />
                      <TypesNotPermittedNote
                        types={result.typesNotPermitted}
                        class="text-xs text-muted-foreground"
                      />
                      <SkippedRecordsNote
                        deleted={result.itemsSkipped}
                        refused={result.itemsRefused}
                        unreadable={result.itemsUnreadable}
                        dosesUnreadable={result.dosesUnreadable}
                        carbsLeftOut={result.carbsLeftOut}
                        foodsNotToldApart={result.foodsNotToldApart}
                        carbsInExchanges={result.carbsInExchanges}
                        unreadableBasalPrograms={result.unreadableBasalPrograms}
                        unansweredDays={result.unansweredDays}
                        heldByAnotherSource={result.itemsHeldByAnotherSource}
                        historyToCome={result.historyToCome}
                        class="text-xs text-muted-foreground"
                      />
                    </div>
                  </div>
                  <div class="text-right text-xs text-muted-foreground">
                    {#if result.durationMs != null}
                      {result.durationMs}ms
                    {/if}
                  </div>
                </Item>
              {/each}
            </div>
          </div>
        {/if}
      {/if}
    </div>

    <Dialog.Footer>
      <Button variant="outline" onclick={() => (open = false)}>Close</Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
