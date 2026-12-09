<script module lang="ts">
  import type {
    AvailableConnector,
    ConnectorStatusDto,
  } from "@nocturne/api-client";

  export type ConnectorStatusWithDescription = ConnectorStatusDto &
    Pick<AvailableConnector, "description">;
</script>

<script lang="ts">
  import { ConnectorState, ConnectorReachability } from "#lib/constants/connector-states.js";
  import * as Dialog from "#lib/components/ui/dialog/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import * as Tooltip from "#lib/components/ui/tooltip/index.js";
  import { dataTypeLabel } from "#lib/utils/data-type-labels.svelte.js";
  import { triggerConnectorSync } from "#lib/api/generated/services.generated.remote.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { canSetUpConnectors } from "#lib/authorization/connector-setup.js";
  import { page } from "$app/state";
  import Cloud from "@lucide/svelte/icons/cloud";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Clock from "@lucide/svelte/icons/clock";
  import CheckCircle from "@lucide/svelte/icons/circle-check-big";
  import WifiOff from "@lucide/svelte/icons/wifi-off";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import TriangleAlert from "@lucide/svelte/icons/triangle-alert";
  import Download from "@lucide/svelte/icons/download";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import Database from "@lucide/svelte/icons/database";
  import Wrench from "@lucide/svelte/icons/wrench";
  import {
    ConnectorWriteBackPause,
    SyncDataType,
    type ConnectorCapabilities,
    type SyncResult,
  } from "@nocturne/api-client";
  import type { SyncRequestInput } from "@nocturne/api-client/schemas";
  import { formatNumber } from "#lib/utils/formatting.js";
  import ConnectionTime from "./ConnectionTime.svelte";
  import HistoryReach from "./HistoryReach.svelte";
  import { SkippedRecordsNote } from "#lib/components/shared/index.js";

  interface Props {
    open: boolean;
    selectedConnector: ConnectorStatusWithDescription | null;
    selectedConnectorCapabilities: ConnectorCapabilities | null;
    onSyncComplete?: () => Promise<void>;
  }

  let {
    open = $bindable(false),
    selectedConnector = null,
    selectedConnectorCapabilities = null,
    onSyncComplete,
  }: Props = $props();

  const canSync = $derived(
    canSetUpConnectors(
      page.data.effectivePermissions,
      page.data.refusedAsDemoSubject
    )
  );

  let granularSyncFrom = $state("");
  let granularSyncTo = $state("");
  let isGranularSyncing = $state(false);
  let granularSyncResult = $state<SyncResult | null>(null);

  let isFoodOnlySyncing = $state(false);
  let foodOnlySyncResult = $state<SyncResult | null>(null);

  $effect(() => {
    if (open) {
      const now = new Date();
      const thirtyDaysAgo = new Date(now.getTime() - 30 * 24 * 60 * 60 * 1000);
      const formatLocal = (d: Date) => {
        const offset = d.getTimezoneOffset() * 60000;
        return new Date(d.getTime() - offset).toISOString().slice(0, 16);
      };
      if (!granularSyncTo) granularSyncTo = formatLocal(now);
      if (!granularSyncFrom) granularSyncFrom = formatLocal(thirtyDaysAgo);
    }
  });

  const selectedRange = () => ({
    from: new Date(granularSyncFrom).toISOString(),
    to: new Date(granularSyncTo).toISOString(),
  });

  /**
   * The sync's own result stands whatever the callback does, so a refresh the
   * caller could not complete is left to the caller to report.
   */
  async function notifyComplete() {
    if (!onSyncComplete) return;
    try {
      await onSyncComplete();
    } catch (e) {
      console.error("Failed to refresh after a connector sync", e);
    }
  }

  /**
   * A refused sync reports itself through the same result panel as a partial
   * one, so a rejection becomes a result rather than propagating.
   */
  async function requestSync(
    connectorId: string,
    request: SyncRequestInput,
    fallback: string
  ): Promise<SyncResult> {
    try {
      return await triggerConnectorSync({ id: connectorId, request });
    } catch (e) {
      return {
        success: false,
        message: describeSubmitError(e, fallback),
        errors: [],
        itemsSynced: {},
      };
    }
  }

  async function triggerGranularSync() {
    const connectorId = selectedConnector?.id;
    if (!connectorId) return;

    const supportsHistoricalSync =
      selectedConnectorCapabilities?.supportsHistoricalSync ?? true;

    isGranularSyncing = true;
    granularSyncResult = null;

    try {
      granularSyncResult = await requestSync(
        connectorId,
        supportsHistoricalSync ? selectedRange() : {},
        "We could not start the sync. Try again."
      );
      await notifyComplete();
    } finally {
      isGranularSyncing = false;
    }
  }

  async function triggerFoodOnlySync() {
    const connectorId = selectedConnector?.id;
    if (!connectorId) return;
    isFoodOnlySyncing = true;
    foodOnlySyncResult = null;

    try {
      foodOnlySyncResult = await requestSync(
        connectorId,
        { ...selectedRange(), dataTypes: [SyncDataType.Food] },
        "We could not download the food data. Try again."
      );
      if (foodOnlySyncResult.success) await notifyComplete();
    } finally {
      isFoodOnlySyncing = false;
    }
  }
</script>

<!--
  A failed sync is usually a partial one, so this total is the only thing that says how much of the
  run still landed.
-->
{#snippet syncedTotal(items: SyncResult["itemsSynced"])}
  {#if items}
    ({Object.values(items).reduce((a, b) => (a || 0) + (b || 0), 0)} items)
  {/if}
{/snippet}

<Dialog.Root bind:open>
  <Dialog.Content class="max-w-md">
    {#if selectedConnector}
      <Dialog.Header>
        <Dialog.Title class="flex items-center gap-2">
          <Cloud class="h-5 w-5" />
          {selectedConnector.name}
        </Dialog.Title>
        <Dialog.Description>
          Connector health and data metrics
        </Dialog.Description>
      </Dialog.Header>

      <div class="space-y-4 py-4">
        <div class="flex items-center justify-between">
          <span class="text-sm font-medium">Status</span>
          {#if selectedConnector.state === ConnectorState.Syncing}
            <Badge variant="info">
              <Loader2 class="h-3 w-3 mr-1 animate-spin" />
              Syncing...
            </Badge>
          {:else if selectedConnector.state === ConnectorState.BackingOff}
            <Badge variant="warning">
              <Clock class="h-3 w-3 mr-1" />
              Backing off
            </Badge>
          {:else if selectedConnector.isHealthy}
            <Badge variant="success">
              <CheckCircle class="h-3 w-3 mr-1" />
              Healthy
            </Badge>
          {:else if selectedConnector.state === ConnectorState.Stalled}
            <Badge variant="warning">
              <TriangleAlert class="h-3 w-3 mr-1" />
              No new readings
            </Badge>
          {:else if selectedConnector.state === ConnectorState.Disabled}
            <Badge variant="secondary">
              <WifiOff class="h-3 w-3 mr-1" />
              Disabled
            </Badge>
          {:else if selectedConnector.status === ConnectorReachability.Unreachable || selectedConnector.state === ConnectorState.Offline}
            <Badge variant="outline">
              <WifiOff class="h-3 w-3 mr-1" />
              Offline
            </Badge>
          {:else}
            <Badge variant="destructive">
              <AlertCircle class="h-3 w-3 mr-1" />
              {selectedConnector.stateMessage ??
                selectedConnector.state ??
                "Error"}
            </Badge>
          {/if}
        </div>

        {#if selectedConnector.description}
          <div class="text-sm text-muted-foreground">
            {selectedConnector.description}
          </div>
        {/if}

        {#if selectedConnectorCapabilities}
          {#if selectedConnectorCapabilities.supportsHistoricalSync === false}
            <div
              class="rounded-lg border border-info/30 bg-info/10 p-3 text-xs text-info"
            >
              Historical sync is not supported for this connector.
            </div>
          {:else if selectedConnectorCapabilities.supportsHistoricalSync}
            <div class="text-xs text-muted-foreground">
              <HistoryReach reach={selectedConnectorCapabilities.historyReach} />
            </div>
          {/if}
        {/if}

        {#if selectedConnector.state === ConnectorState.Disabled}
          <div
            class="rounded-lg border border-border bg-muted/50 p-4"
          >
            <div class="flex items-center gap-2 text-muted-foreground">
              <WifiOff class="h-5 w-5" />
              <span class="font-medium">Connector disabled</span>
            </div>
            <p class="text-sm text-muted-foreground mt-1">
              This connector is not currently enabled, but historical data from
              previous syncs is still stored. Enable the connector in your
              server configuration to resume syncing, or delete the data below.
            </p>
          </div>
        {:else if selectedConnector.state === ConnectorState.Stalled}
          <div class="rounded-lg border border-warning/30 bg-warning/10 p-4">
            <div class="flex items-center gap-2 text-warning">
              <TriangleAlert class="h-5 w-5" />
              <span class="font-medium">No new readings</span>
            </div>
            <p class="text-sm text-muted-foreground mt-1">
              The sync works, but the source sends no glucose readings. Make
              sure that sharing is on in the app for your sensor, then sync
              again. Nocturne gets the readings that the source still keeps.
            </p>
          </div>
        {:else if selectedConnector.state === ConnectorState.Offline}
          <div
            class="rounded-lg border border-border bg-muted/50 p-4"
          >
            <div class="flex items-center gap-2 text-muted-foreground">
              <WifiOff class="h-5 w-5" />
              <span class="font-medium">Connector not running</span>
            </div>
            <p class="text-sm text-muted-foreground mt-1">
              This connector is not currently running, but data from previous
              syncs is still stored. You can delete this data below.
            </p>
          </div>
        {/if}

        {#if selectedConnector.writeBackPause != null}
          <div
            class="rounded-lg border border-warning/30 bg-warning/10 p-4"
            data-testid="write-back-paused"
          >
            <div class="flex items-center gap-2 text-warning">
              <TriangleAlert class="h-5 w-5" />
              <span class="font-medium">Write-back is paused</span>
            </div>
            <p class="text-sm text-muted-foreground mt-1">
              {#if selectedConnector.writeBackPause === ConnectorWriteBackPause.NeedsApiSecret}
                The source refused a write because no API secret is set.
              {:else}
                The source refused the API secret.
              {/if}
              {#if selectedConnector.isHealthy}
                Reading from the source still works.
              {/if}
              Nocturne does not send the records it saves while write-back is paused.
              Save the connector settings with the correct API secret to start write-back
              again.
            </p>
          </div>
        {/if}

        {#if selectedConnector.status !== ConnectorReachability.Unreachable || selectedConnector.totalEntries}
          <Separator />

          <div class="space-y-3">
            <div class="flex items-center justify-between">
              <span class="text-sm text-muted-foreground">
                {#if selectedConnector.totalEntriesWindowDays == null}
                  Records in total
                {:else}
                  Records in the last {selectedConnector.totalEntriesWindowDays} days
                {/if}
              </span>
              <Tooltip.Root>
                <Tooltip.Trigger variant="term">
                  <span class="font-mono font-medium">
                    {formatNumber(selectedConnector.totalEntries)}
                  </span>
                </Tooltip.Trigger>
                <Tooltip.Content
                  variant="popover"
                  class="z-50 overflow-hidden"
                >
                  {#if selectedConnector.totalItemsBreakdown && Object.keys(selectedConnector.totalItemsBreakdown).length > 0}
                    <div class="space-y-1">
                      <div
                        class="font-medium text-xs text-muted-foreground mb-1"
                      >
                        Breakdown by type:
                      </div>
                      {#each Object.entries(selectedConnector.totalItemsBreakdown) as [type, count] (type)}
                        <div class="flex justify-between gap-4 text-xs">
                          <span>{dataTypeLabel(type)}</span>
                          <span class="font-mono">
                            {formatNumber(count)}
                          </span>
                        </div>
                      {/each}
                    </div>
                  {:else}
                    <span class="text-xs">No breakdown available</span>
                  {/if}
                </Tooltip.Content>
              </Tooltip.Root>
            </div>
            <div class="flex items-center justify-between">
              <span class="text-sm text-muted-foreground">
                Records in last 24 hours
              </span>
              <Tooltip.Root>
                <Tooltip.Trigger variant="term">
                  <span class="font-mono font-medium">
                    {formatNumber(selectedConnector.entriesLast24Hours)}
                  </span>
                </Tooltip.Trigger>
                <Tooltip.Content
                  variant="popover"
                  class="z-50 overflow-hidden"
                >
                  {#if selectedConnector.itemsLast24HoursBreakdown && Object.keys(selectedConnector.itemsLast24HoursBreakdown).length > 0}
                    <div class="space-y-1">
                      <div
                        class="font-medium text-xs text-muted-foreground mb-1"
                      >
                        Breakdown by type:
                      </div>
                      {#each Object.entries(selectedConnector.itemsLast24HoursBreakdown) as [type, count] (type)}
                        <div class="flex justify-between gap-4 text-xs">
                          <span>{dataTypeLabel(type)}</span>
                          <span class="font-mono">
                            {formatNumber(count)}
                          </span>
                        </div>
                      {/each}
                    </div>
                  {:else}
                    <span class="text-xs">No breakdown available</span>
                  {/if}
                </Tooltip.Content>
              </Tooltip.Root>
            </div>
            {#if selectedConnector.lastEntryTime}
              <div class="flex items-center justify-between">
                <span class="text-sm text-muted-foreground">
                  Last record received
                </span>
                <span class="font-medium">
                  <ConnectionTime at={selectedConnector.lastEntryTime} fallback="Never" />
                </span>
              </div>
            {/if}
            {#if selectedConnector.lastSuccessfulSync}
              <div class="flex items-center justify-between">
                <span class="text-sm text-muted-foreground">
                  Last successful sync
                </span>
                <span class="font-medium">
                  <ConnectionTime at={selectedConnector.lastSuccessfulSync} fallback="Never" />
                </span>
              </div>
            {/if}
            {#if !selectedConnector.isHealthy && selectedConnector.lastSyncAttempt}
              <div class="flex items-center justify-between">
                <span class="text-sm text-muted-foreground">
                  Last sync attempt
                </span>
                <span class="font-medium text-destructive">
                  <ConnectionTime at={selectedConnector.lastSyncAttempt} fallback="Never" />
                </span>
              </div>
            {/if}
          </div>
        {:else if selectedConnector.status === ConnectorReachability.Unreachable}
          <div
            class="rounded-lg border border-border bg-muted/50 p-4"
          >
            <div class="flex items-center gap-2 text-muted-foreground">
              <WifiOff class="h-5 w-5" />
              <span class="font-medium">Connector offline</span>
            </div>
            <p class="text-sm text-muted-foreground mt-1">
              This connector is not currently running or cannot be reached.
              Check your server configuration and logs.
            </p>
          </div>
        {/if}

        {#if canSync && (selectedConnector.isHealthy || selectedConnector.state === ConnectorState.Configured || selectedConnector.state === ConnectorState.Stalled) && selectedConnector.state !== ConnectorState.Offline && (selectedConnectorCapabilities?.supportsManualSync ?? true)}
          <Separator />

          <div class="@container space-y-3">
            <div class="flex items-center gap-2">
              <Download class="h-4 w-4" />
              <h4 class="font-medium text-sm">
                {#if selectedConnectorCapabilities?.supportsHistoricalSync === false}
                  Sync recent data
                {:else}
                  Sync a date range
                {/if}
              </h4>
            </div>
            {#if selectedConnectorCapabilities?.supportsHistoricalSync === false}
              <p class="text-xs text-muted-foreground">
                This connector only supports recent syncs.
              </p>
            {:else}
              <p class="text-xs text-muted-foreground">
                Select a date range to re-sync specific data.
              </p>
              <div class="grid gap-2 @sm:grid-cols-2">
                <div class="space-y-1">
                  <label for="granular-sync-from" class="text-xs font-medium">
                    From
                  </label>
                  <Input
                    type="datetime-local"
                    id="granular-sync-from"
                    bind:value={granularSyncFrom}
                  />
                </div>
                <div class="space-y-1">
                  <label for="granular-sync-to" class="text-xs font-medium">
                    To
                  </label>
                  <Input
                    type="datetime-local"
                    id="granular-sync-to"
                    bind:value={granularSyncTo}
                  />
                </div>
              </div>
            {/if}

            {#if granularSyncResult}
              <div
                class="text-xs p-2 rounded {granularSyncResult.success
                  ? 'bg-success/10 text-success'
                  : 'bg-destructive/10 text-destructive'}"
              >
                {#if granularSyncResult.success}
                  <CheckCircle class="inline h-3 w-3 mr-1" />
                  Sync initiated successfully
                  {@render syncedTotal(granularSyncResult.itemsSynced)}
                {:else}
                  <AlertCircle class="inline h-3 w-3 mr-1" />
                  {granularSyncResult.message || "Sync failed"}
                  {@render syncedTotal(granularSyncResult.itemsSynced)}
                {/if}
                <SkippedRecordsNote
                  deleted={granularSyncResult.itemsSkipped}
                  refused={granularSyncResult.itemsRefused}
                  class="mt-1 text-muted-foreground"
                />
              </div>
            {/if}

            <Button
              size="sm"
              variant="outline"
              class="w-full"
              onclick={triggerGranularSync}
              disabled={isGranularSyncing}
            >
              {#if isGranularSyncing}
                <Loader2 class="h-3 w-3 animate-spin" />
                Syncing...
              {:else}
                <RefreshCw class="h-3 w-3" />
                {#if selectedConnectorCapabilities?.supportsHistoricalSync === false}
                  Sync recent data
                {:else}
                  Sync a date range
                {/if}
              {/if}
            </Button>
          </div>

          {#if selectedConnector?.id === "myfitnesspal"}
            <Separator />

            <div class="space-y-3">
              <div class="flex items-center gap-2">
                <Database class="h-4 w-4" />
                <h4 class="font-medium text-sm">Food definitions</h4>
              </div>
              <p class="text-xs text-muted-foreground">
                Download food data from MyFitnessPal for the date range above,
                without creating treatments. Useful for populating your food
                database.
              </p>

              {#if foodOnlySyncResult}
                <div
                  class="text-xs p-2 rounded {foodOnlySyncResult.success
                    ? 'bg-success/10 text-success'
                    : 'bg-destructive/10 text-destructive'}"
                >
                  {#if foodOnlySyncResult.success}
                    <CheckCircle class="inline h-3 w-3 mr-1" />
                    Food sync completed
                    {#if foodOnlySyncResult.itemsSynced?.Food}
                      ({foodOnlySyncResult.itemsSynced.Food} foods imported)
                    {/if}
                  {:else}
                    <AlertCircle class="inline h-3 w-3 mr-1" />
                    {foodOnlySyncResult.message || "Food sync failed"}
                  {/if}
                  <SkippedRecordsNote
                    deleted={foodOnlySyncResult.itemsSkipped}
                    refused={foodOnlySyncResult.itemsRefused}
                    class="mt-1 text-muted-foreground"
                  />
                </div>
              {/if}

              <Button
                size="sm"
                variant="outline"
                class="w-full"
                onclick={triggerFoodOnlySync}
                disabled={isFoodOnlySyncing}
              >
                {#if isFoodOnlySyncing}
                  <Loader2 class="h-3 w-3 animate-spin" />
                  Downloading...
                {:else}
                  <Download class="h-3 w-3" />
                  Download food definitions
                {/if}
              </Button>
            </div>
          {/if}
        {/if}
      </div>

      <Dialog.Footer>
        <Button variant="outline" onclick={() => (open = false)}>Close</Button>
        <Button
          variant="outline"
          href="/settings/connectors/{selectedConnector.id?.toLowerCase()}"
        >
          <Wrench class="h-4 w-4" />
          Configure
        </Button>
      </Dialog.Footer>
    {/if}
  </Dialog.Content>
</Dialog.Root>
