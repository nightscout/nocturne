<script lang="ts">
  import { formatLocale } from "#lib/utils/formatting.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Item } from "#lib/components/ui/item/index.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Download from "@lucide/svelte/icons/download";
  import CheckCircle from "@lucide/svelte/icons/circle-check-big";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import { EmptyState } from "#lib/components/shared/index.js";
  import type { SyncResult } from "@nocturne/api-client";
  import type { SyncProgressEvent } from "#lib/websocket/types.js";
  import { formatSyncMessage } from "#lib/utils/sync-messages.svelte.js";
  import { tick } from "svelte";
  import { plural } from "#lib/utils/plural.js";

  interface LogEntry {
    time: string;
    message: string;
  }

  interface Props {
    open: boolean;
    isManualSyncing: boolean;
    manualSyncResults: Record<string, SyncResult> | null;
    syncProgress: SyncProgressEvent | null;
    /** Connector names by id, for the results. An id with no name shows as the id. */
    connectorNames?: Record<string, string | undefined>;
  }

  let {
    open = $bindable(false),
    isManualSyncing = false,
    manualSyncResults = null,
    syncProgress = null,
    connectorNames = {},
  }: Props = $props();

  let logEntries = $state<LogEntry[]>([]);
  let logContainer: HTMLDivElement | undefined = $state();

  $effect(() => {
    if (syncProgress?.messageType) {
      const entry: LogEntry = {
        time: new Date().toLocaleTimeString(formatLocale(), { hour: "2-digit", minute: "2-digit", second: "2-digit" }),
        message: formatSyncMessage(syncProgress.messageType, syncProgress.messageParams),
      };
      logEntries = [...logEntries, entry];
      tick().then(() => {
        logContainer?.scrollTo({ top: logContainer.scrollHeight, behavior: "smooth" });
      });
    }
  });

  // Clear log when dialog closes
  $effect(() => {
    if (!open) {
      logEntries = [];
    }
  });

  const connectorResults = $derived(Object.entries(manualSyncResults ?? {}));
  const totalConnectors = $derived(connectorResults.length);
  const successfulConnectors = $derived(
    connectorResults.filter(([, result]) => result.success).length,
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
      <Dialog.Description>
        Re-sync data from all enabled connectors for the configured lookback
        period
      </Dialog.Description>
    </Dialog.Header>

    <div class="space-y-4 py-4">
      {#if isManualSyncing}
        <div class="space-y-3">
          <div class="flex items-center gap-2">
            <Loader2 class="h-4 w-4 animate-spin text-primary" />
            <p class="text-sm text-muted-foreground">
              {syncProgress?.connectorName ?? "Connector"} is syncing...
            </p>
          </div>
          {#if logEntries.length > 0}
            <div
              bind:this={logContainer}
              class="max-h-48 overflow-y-auto rounded-md border bg-muted/30 p-3 font-mono text-xs space-y-1"
            >
              {#each logEntries as entry, i (i)}
                <div class="flex gap-2">
                  <span class="text-muted-foreground shrink-0">{entry.time}</span>
                  <span>{entry.message}</span>
                </div>
              {/each}
            </div>
          {/if}
        </div>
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
              <span class="font-medium">
                Sync finished with {failedConnectors} failed
              </span>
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
                      {#if !result.success && result.message}
                        <p class="text-xs text-muted-foreground">
                          {result.message}
                        </p>
                      {/if}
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
      <Button variant="outline" onclick={() => (open = false)}>
        Close
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
