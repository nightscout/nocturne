<script lang="ts">
  import { page } from "$app/state";
  import { SvelteSet } from "svelte/reactivity";
  import {
    getConnectorCapabilities,
    resetConnectorCursor,
  } from "#lib/api/generated/services.generated.remote.js";
  import { held } from "#lib/api/held-query.svelte.js";
  import { SyncDataType } from "@nocturne/api-client";
  import type { SyncResult } from "@nocturne/api-client";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Checkbox } from "#lib/components/ui/checkbox/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import CheckCircle from "@lucide/svelte/icons/circle-check-big";
  import History from "@lucide/svelte/icons/history";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { dataTypeLabel } from "#lib/utils/data-type-labels.svelte.js";
  import { formatList, formatMediumDate } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import { syncReasonText } from "#lib/connectors/connector-sync-reason.svelte.js";
  import { SkippedRecordsNote } from "#lib/components/shared/index.js";
  import TypesNotPermittedNote from "#lib/components/connectors/TypesNotPermittedNote.svelte";
  import SyncedTotal from "#lib/components/connectors/SyncedTotal.svelte";
  import { getGlookoMode } from "#lib/api/generated/glookoModes.generated.remote.js";
  import { canRepullHistory, REPULL_HISTORY_ID } from "./repull-history.js";

  let { connectorId }: { connectorId: string } = $props();

  const FALLBACK_ERROR = "We could not start the re-download. Try again.";

  const effectivePermissions: string[] = $derived(page.data.effectivePermissions ?? []);
  const canRepull = $derived(canRepullHistory(effectivePermissions));

  const allDataTypes: SyncDataType[] = Object.values(SyncDataType);
  const capabilities = $derived(held(getConnectorCapabilities(connectorId)).current ?? null);
  const supported = $derived(capabilities?.supportedDataTypes ?? []);
  const dataTypes = $derived<SyncDataType[]>(
    supported.length > 0 ? allDataTypes.filter((type) => supported.includes(type)) : allDataTypes
  );

  let fromDate = $state("");

  // A change of the sync mode of Glooko can leave older records of another mode, which no sync reads again.
  const glookoMode = $derived(
    connectorId.toLowerCase() === "glooko" ? getGlookoMode(undefined) : null
  );
  const readsFrom = $derived(glookoMode?.current?.readsFrom ?? null);
  const startsLater = $derived(
    readsFrom !== null && fromDate !== "" && new Date(`${fromDate}T00:00:00Z`) < new Date(readsFrom)
  );
  const excludedTypes = new SvelteSet<string>();
  const selectedDataTypes = $derived(dataTypes.filter((type) => !excludedTypes.has(type)));

  let confirmOpen = $state(false);
  let isRunning = $state(false);
  let elapsedSeconds = $state(0);
  let result = $state<SyncResult | null>(null);
  let errorMessage = $state<string | null>(null);

  const canSubmit = $derived(fromDate !== "" && selectedDataTypes.length > 0 && !isRunning);

  function countFor(type: SyncDataType): number {
    return result?.itemsSynced?.[type] ?? 0;
  }

  const syncedSummary = $derived(
    formatList(
      dataTypes
        .filter((type) => countFor(type) > 0)
        .map((type) => `${dataTypeLabel(type)}: ${countFor(type)}`),
      "unit"
    )
  );

  // The request is answered synchronously, so the only honest progress signal is how long the
  // person has been waiting.
  $effect(() => {
    if (!isRunning) return;
    const startedAt = Date.now();
    elapsedSeconds = 0;
    const handle = setInterval(() => {
      elapsedSeconds = Math.round((Date.now() - startedAt) / 1000);
    }, 1000);
    return () => clearInterval(handle);
  });

  async function runRepull() {
    if (!fromDate || selectedDataTypes.length === 0) return;

    confirmOpen = false;
    isRunning = true;
    result = null;
    errorMessage = null;
    try {
      result = await resetConnectorCursor({
        id: connectorId,
        request: {
          from: new Date(`${fromDate}T00:00:00Z`).toISOString(),
          dataTypes: selectedDataTypes,
        },
      });
    } catch (err) {
      errorMessage = describeSubmitError(err, FALLBACK_ERROR);
    } finally {
      isRunning = false;
    }
  }
</script>

{#if canRepull}
  <Card id={REPULL_HISTORY_ID} data-testid="repull-history" class="scroll-mt-20">
    <CardHeader>
      <CardTitle class="flex items-center gap-2">
        <History class="h-5 w-5" />
        Fill in missing history
      </CardTitle>
      <CardDescription>
        Download past data again to fill a gap that a normal refresh cannot reach
      </CardDescription>
    </CardHeader>
    <CardContent class="space-y-4">
      <p class="text-sm text-muted-foreground">
        A refresh only looks for data newer than the most recent reading you already have, so it can
        never fill a gap further back in your history. This downloads everything from the day you
        choose up to now. Readings you already have are matched and kept, so running it again will
        not duplicate anything.
      </p>

      <Alert.Root>
        <AlertTriangle class="h-4 w-4" />
        <Alert.Title>This runs while you wait</Alert.Title>
        <Alert.Description>
          A long date range can take several minutes. Keep this tab open. If the page stops waiting
          before it finishes, the download usually carries on in the background. Check your data
          again in a few minutes before starting another one. Choose the shortest range and the
          fewest kinds of data that cover your gap.
        </Alert.Description>
      </Alert.Root>

      <div class="space-y-2">
        <Label for="repull-from">Download from</Label>
        <Input
          id="repull-from"
          type="date"
          bind:value={fromDate}
          disabled={isRunning}
          class="w-full @md:w-64"
        />
        <p class="text-xs text-muted-foreground">Pick the day your data starts missing from.</p>
        {#if readsFrom && startsLater}
          <p class="text-sm" data-testid="repull-mode-limit">
            Nocturne downloads only from {formatMediumDate(readsFrom)}. Your older records are from
            another sync mode, and a second copy of them would count twice. To download from an
            earlier date, select "Delete data" on this page, and then select "Allow re-import".
            After that, download your history here.
          </p>
        {/if}
      </div>

      <fieldset class="space-y-2" disabled={isRunning}>
        <legend class="text-sm font-medium">What to download</legend>
        <div class="grid grid-cols-2 gap-2 @md:grid-cols-3">
          {#each dataTypes as type (type)}
            <div class="flex items-center gap-2">
              <Checkbox
                id="repull-type-{type}"
                checked={!excludedTypes.has(type)}
                onCheckedChange={(checked: boolean) =>
                  checked ? excludedTypes.delete(type) : excludedTypes.add(type)
                }
                data-testid="repull-type-{type}"
              />
              <Label for="repull-type-{type}" variant="option">
                {dataTypeLabel(type)}
              </Label>
            </div>
          {/each}
        </div>
      </fieldset>

      <div class="flex items-center gap-3">
        <Button
          onclick={() => (confirmOpen = true)}
          disabled={!canSubmit}
          data-testid="repull-history-start"
        >
          {#if isRunning}
            <Loader2 class="mr-2 h-4 w-4 animate-spin" />
            Downloading...
          {:else}
            <History class="mr-2 h-4 w-4" />
            Download history
          {/if}
        </Button>
        {#if isRunning}
          <span class="text-sm text-muted-foreground">{elapsedSeconds}s elapsed</span>
        {/if}
      </div>

      {#if errorMessage}
        <Alert.Root variant="destructive" data-testid="repull-error">
          <AlertTriangle class="h-4 w-4" />
          <Alert.Description>
            {errorMessage} If it ran for a long time before this, it may still be finishing on the
            server. Check your data before trying again.
          </Alert.Description>
        </Alert.Root>
      {:else if result}
        <Alert.Root variant={result.success ? undefined : "destructive"}>
          {#if result.success}
            <CheckCircle class="h-4 w-4" />
          {:else}
            <AlertTriangle class="h-4 w-4" />
          {/if}
          <Alert.Description>
            {#if result.success}
              Finished.
              {#if syncedSummary}
                {syncedSummary}
              {:else}
                Nothing new was found for that range.
              {/if}
            {:else}
              {syncReasonText(result.reason, result.sourceEnd, result.failedRead)}
              <SyncedTotal items={result.itemsSynced} />
            {/if}
            <TypesNotPermittedNote types={result.typesNotPermitted} />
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
            />
          </Alert.Description>
        </Alert.Root>
      {/if}
    </CardContent>
  </Card>

  <ConfirmDialog
    bind:open={confirmOpen}
    title="Download history from {fromDate}?"
    confirmLabel="Download history"
    busy={isRunning}
    onConfirm={runRepull}
  >
    {#snippet description()}
      {#if selectedDataTypes.length === dataTypes.length}
        This downloads every kind of data from {fromDate} up to now.
      {:else}
        This downloads
        {plural(selectedDataTypes.length, ["# kind of data", "# kinds of data"])} from {fromDate} up
        to now.
      {/if}
      It runs while you wait and can take several minutes, so keep this tab open until it finishes.
    {/snippet}
  </ConfirmDialog>
{/if}
