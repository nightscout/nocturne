<script lang="ts">
  import { resolve } from "$app/paths";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { held } from "#lib/api/held-query.svelte.js";
  import {
    healthMetricLabel,
    healthSourceName,
    healthSourceQuery,
    healthSourceScopes,
    healthSourceWriteScope,
    isSourceOf,
    preferredSource,
    type HealthSourceMetric,
  } from "#lib/components/settings/health-sources.svelte.js";

  /** The data source the connector stores its records under. */
  let { dataSource }: { dataSource: string } = $props();

  const metrics: HealthSourceMetric[] = ["steps", "heartRate"];
  const readable = $derived(
    metrics.filter((metric) =>
      satisfiesScope(page.data.effectivePermissions ?? [], healthSourceScopes[metric])
    )
  );
  /** The measurements for which this connector is one of several sources. */
  const shared = $derived(
    readable.flatMap((metric) => {
      const list = held(healthSourceQuery(metric)).current;
      const sources = list?.sources ?? [];
      const preferred = preferredSource(list);
      return preferred &&
        sources.length > 1 &&
        sources.some((s) => isSourceOf(s.dataSource, dataSource))
        ? [{ metric, preferred }]
        : [];
    })
  );
</script>

{#if shared.length > 0}
  <div class="space-y-2 rounded-lg border p-4 text-sm" data-testid="health-source-note">
    <p>More than one source sent this data. Each day shows one source, and this one comes first:</p>
    <ul class="list-disc space-y-1 pl-5">
      {#each shared as { metric, preferred } (metric)}
        <li>{healthMetricLabel(metric)}: {healthSourceName(preferred.dataSource)}</li>
      {/each}
    </ul>
    {#if satisfiesScope(page.data.effectivePermissions ?? [], healthSourceWriteScope)}
      <p>
        <a class="underline" href={resolve("/(authenticated)/settings/data-quality")}>
          Choose the source in Data quality
        </a>
      </p>
    {/if}
  </div>
{/if}
