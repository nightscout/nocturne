<script lang="ts">
  import { patchDataQualitySettings } from "#lib/api/generated/uiSettings.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
  } from "#lib/components/ui/select/index.js";
  import { formatMediumDate } from "#lib/utils/formatting.js";
  import { toast } from "svelte-sonner";
  import {
    healthMetricLabel,
    healthSourceName,
    healthSourceQuery,
    preferredSource,
    type HealthSourceMetric,
  } from "./health-sources.svelte.js";

  let { metric, canChange }: { metric: HealthSourceMetric; canChange: boolean } = $props();

  /** What the API reads as no choice. */
  const AUTOMATIC = "";

  const id = $derived(`health-source-${metric}`);
  const query = $derived(healthSourceQuery(metric));
  const list = $derived(query.current);
  const sources = $derived(list?.sources ?? []);
  const chosen = $derived(list?.chosen ?? AUTOMATIC);
  const preferred = $derived(preferredSource(list));
  const chosenIsListed = $derived(
    chosen === AUTOMATIC || sources.some((source) => source.isChosen)
  );

  const choices = $derived([
    ...(chosenIsListed ? [] : [chosen]),
    ...sources.flatMap((source) =>
      source.dataSource && (source.counts || source.isChosen) ? [source.dataSource] : []
    ),
  ]);
  const value = $derived(sources.find((source) => source.isChosen)?.dataSource ?? chosen);

  /** The choice on its way to the server, shown until the read after it answers. */
  let pending = $state<string | null>(null);
  const shown = $derived(pending ?? value);

  async function choose(source: string) {
    if (pending !== null || source === value) return;
    pending = source;
    try {
      await patchDataQualitySettings({ healthSources: { [metric]: source } });
      try {
        await query.refresh();
      } catch {
        // The choice is stored, so the reason and advice of a failed save would mislead here.
        toast.error(
          "Nocturne saved the source, but could not load the list again. Refresh the page."
        );
      }
    } catch (err) {
      toast.error(describeSubmitError(err, "Could not save. Check your connection and try again."));
    } finally {
      pending = null;
    }
  }
</script>

<div class="space-y-2" data-testid={id}>
  <p id="{id}-label" class="text-sm font-medium">{healthMetricLabel(metric)}</p>
  {#if list}
    {#if sources.length === 0 && chosen === AUTOMATIC}
      <p class="text-sm text-muted-foreground">
        {#if list.leavesOutOlder}
          No source sent this data in the last 24 hours. Your access does not show older data.
        {:else}
          No source sent this data yet.
        {/if}
      </p>
    {:else}
      <!-- A function binding, so a refused choice leaves the select on the stored one and can be made again. -->
      <Select type="single" bind:value={() => shown, choose} disabled={!canChange}>
        <SelectTrigger {id} class="w-full" aria-labelledby="{id}-label {id}-value">
          <span id="{id}-value">
            {shown === AUTOMATIC ? "Automatic" : healthSourceName(shown)}
          </span>
        </SelectTrigger>
        <SelectContent>
          <SelectItem value={AUTOMATIC}>Automatic</SelectItem>
          {#each choices as source (source)}
            <SelectItem value={source}>{healthSourceName(source)}</SelectItem>
          {/each}
        </SelectContent>
      </Select>
      <ul class="space-y-1 text-sm text-muted-foreground">
        {#each sources as source (source.dataSource)}
          <li>
            <span class="font-medium text-foreground">{healthSourceName(source.dataSource)}</span>:
            {#if source.newest}
              last data on {formatMediumDate(source.newest)}.
            {/if}
            {#if !source.counts}
              Nocturne does not count these steps, because they are possibly a running counter.
            {:else if source === preferred && sources.length > 1}
              Used first.
            {/if}
          </li>
        {/each}
        {#if list.leavesOutOlder}
          <li>Your access shows only sources with data in the last 24 hours.</li>
        {:else if !chosenIsListed}
          <li>The chosen source has no data. Each day shows the next source that has data.</li>
        {/if}
      </ul>
    {/if}
  {:else if query.error}
    <p role="alert" class="text-sm text-destructive">
      {remoteErrorMessage(query.error, "Could not load the sources. Refresh the page.")}
    </p>
  {:else}
    <p class="text-sm text-muted-foreground">Loading the sources…</p>
  {/if}
</div>
