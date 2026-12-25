<script lang="ts">
  import { patchDataQualitySettings } from "#lib/api/generated/uiSettings.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { Label } from "#lib/components/ui/label/index.js";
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
  const sources = $derived(query.current?.sources ?? []);
  const chosen = $derived(query.current?.chosen ?? AUTOMATIC);
  const preferred = $derived(preferredSource(query.current));

  const choices = $derived.by(() => {
    const named = sources.flatMap((source) =>
      source.dataSource && (source.counts || source.isChosen) ? [source.dataSource] : []
    );
    return chosen !== AUTOMATIC && !sources.some((source) => source.isChosen)
      ? [chosen, ...named]
      : named;
  });
  const value = $derived(sources.find((source) => source.isChosen)?.dataSource ?? chosen);
  const valueLabel = $derived(value === AUTOMATIC ? "Automatic" : healthSourceName(value));

  let saving = $state(false);

  async function choose(source: string) {
    if (source === value) return;
    saving = true;
    try {
      await patchDataQualitySettings({ healthSources: { [metric]: source } });
    } catch (err) {
      toast.error(describeSubmitError(err, "Could not save. Check your connection and try again."));
    }
    await query.refresh();
    saving = false;
  }
</script>

<div class="space-y-2" data-testid={id}>
  <Label for={id}>{healthMetricLabel(metric)}</Label>
  {#if query.error}
    <p role="alert" class="text-sm text-destructive">
      {remoteErrorMessage(query.error, "Could not load the sources. Refresh the page.")}
    </p>
  {:else if query.current && sources.length === 0 && chosen === AUTOMATIC}
    <p class="text-sm text-muted-foreground">No source sent this data yet.</p>
  {:else if query.current}
    <Select type="single" {value} onValueChange={choose} disabled={!canChange || saving}>
      <SelectTrigger {id} class="w-full">{valueLabel}</SelectTrigger>
      <SelectContent>
        <SelectItem value={AUTOMATIC}>Automatic</SelectItem>
        {#each choices as source (source)}
          <SelectItem value={source}>{healthSourceName(source)}</SelectItem>
        {/each}
      </SelectContent>
    </Select>
    <ul class="space-y-1 text-sm text-muted-foreground">
      {#each sources as source (source.dataSource ?? AUTOMATIC)}
        <li>
          <span class="font-medium text-foreground">{healthSourceName(source.dataSource)}</span>:
          last data on {source.newest ? formatMediumDate(source.newest) : ""}.
          {#if !source.counts}
            This source sends a running counter, which Nocturne cannot count.
          {:else if source === preferred && sources.length > 1}
            Used first.
          {/if}
        </li>
      {/each}
      {#if chosen !== AUTOMATIC && !sources.some((source) => source.isChosen)}
        <li>The chosen source has no data. Each day shows the next source.</li>
      {/if}
    </ul>
  {/if}
</div>
