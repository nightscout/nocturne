<!--
  Says how much of a report's period its statistics leave out. A report over the shared range gets it from the reports
  layout; one with its own period controls places it with its own period, or with each of its periods and their names.
-->
<script lang="ts" module>
  /** A period statistics cover: `to` is the first instant after it. */
  export interface StatisticsPeriod {
    from: Date;
    to: Date;
    /** What the report calls the period, where it covers more than one. */
    label?: string;
  }
</script>

<script lang="ts">
  import { page } from "$app/state";
  import { resolve } from "$app/paths";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { getExcludedTime } from "#lib/api/generated/statistics.generated.remote.js";
  import { setReportPrintPreparation } from "#lib/components/reports/print/report-print.svelte.js";
  import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";
  import { plural } from "#lib/utils/plural.js";
  import { visibleReportCategories } from "#lib/navigation/report-navigation.svelte.js";
  import * as Alert from "#lib/components/ui/alert/index.js";
  import EyeOff from "@lucide/svelte/icons/eye-off";

  let { periods, class: className = "" }: { periods: readonly StatisticsPeriod[]; class?: string } =
    $props();

  // The spans are glucose data, so a caller without glucose read sees no note rather than an error.
  const canRead = $derived(satisfiesScope(page.data.effectivePermissions ?? [], "glucose.read"));
  const canOpenDataQuality = $derived(
    visibleReportCategories({
      grantedScopes: page.data.effectivePermissions ?? [],
      anonymous: !page.data.user,
    }).some((c) => c.reports.some((r) => r.href === "/reports/data-quality"))
  );
  const reads = $derived(
    canRead
      ? periods.map(({ from, to, label }) => ({
          label,
          query: getExcludedTime({ startDate: from.toISOString(), endDate: to.toISOString() }),
        }))
      : []
  );
  const excluded = $derived(
    reads.flatMap(({ label, query }) => {
      const minutes = query.current?.minutes ?? 0;
      if (minutes <= 0) return [];
      // A span that exists never reads "0m", as formatElapsedDuration words it.
      // @wc-include
      const duration = minutes < 1 ? "< 1m" : formatMinutesDuration(minutes);
      return [{ label, duration, parts: query.current?.periods ?? 0 }];
    })
  );
  const parts = $derived(excluded.reduce((sum, period) => sum + period.parts, 0));

  /**
   * Resolves once every period is read. Paper without the note would say that the figures use all
   * the readings.
   */
  export async function settle(): Promise<void> {
    await Promise.all(
      reads.map(async ({ query }) => {
        if (query.current) return;
        await query.refresh();
        if (!query.current) throw new Error("The excluded time is not known");
      })
    );
  }
  setReportPrintPreparation(settle);
</script>

{#if excluded.length > 0}
  <Alert.Root variant="info" class={className} data-testid="excluded-time">
    <EyeOff />
    <Alert.Title>
      {#if excluded.length === 1 && !excluded[0].label}
        Statistics do not use {excluded[0].duration} of this report period
      {:else}
        Statistics do not use some of the time in this report
      {/if}
    </Alert.Title>
    <Alert.Description>
      {#if excluded.some((period) => period.label)}
        <ul>
          {#each excluded as period, i (i)}
            <li>{period.label}: {period.duration}</li>
          {/each}
        </ul>
      {/if}
      <p>
        {plural(parts, [
          "One part of the period has readings that a person or the sensor marked as not accurate.",
          "# parts of the period have readings that a person or the sensor marked as not accurate.",
        ])}
        The figures in this report do not use these readings. Nocturne keeps them.
        {#if canOpenDataQuality}
          <a
            class="underline print:no-underline"
            href={resolve("/(authenticated)/reports/data-quality")}
          >
            See data quality
          </a>
        {/if}
      </p>
    </Alert.Description>
  </Alert.Root>
{/if}
