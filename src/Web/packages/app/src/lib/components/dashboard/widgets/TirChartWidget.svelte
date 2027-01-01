<script lang="ts">
  import { onePlacePercent, wholePercent } from "#lib/utils/formatting.js";
  import WidgetCard from "./WidgetCard.svelte";
  import WidgetStatSkeleton from "./WidgetStatSkeleton.svelte";
  import LateHydration from "#lib/components/shared/LateHydration.svelte";
  import TIRStackedChart from "#lib/components/reports/TIRStackedChart.svelte";
  import { tileStatistics } from "../tile-statistics.svelte";
  import { Button } from "#lib/components/ui/button/index.js";
  import ReliabilityBadge from "#lib/components/reports/ReliabilityBadge.svelte";
  import { NotAvailable } from "#lib/components/shared/index.js";
  import { StatisticsPart } from "#lib/api/index.js";
  import StatisticsReadFailed from "./StatisticsReadFailed.svelte";
  import { plural } from "#lib/utils/plural.js";

  // Toggle between today and 90-day average
  let showAverage = $state(false);

  const statistics = tileStatistics();

  function toggleView() {
    showAverage = !showAverage;
  }
</script>

<WidgetCard title="Time in range">
  {#snippet subtitleSnippet()}
    <Button variant="ghost-muted" size="xs" class="-mr-2" onclick={toggleView}>
      {showAverage ? "90-Day Avg" : "Last 24h"}
    </Button>
  {/snippet}

  {#if !statistics.current}
    <WidgetStatSkeleton shape="tir" />
  {:else}
    {#await statistics.current}
      <WidgetStatSkeleton shape="tir" />
    {:then stats}
      {@const tirToday = stats?.lastDay?.analytics?.timeInRange}
      {@const tir90 = stats?.last90Days?.analytics?.timeInRange}

      <!-- Select which data to display based on toggle -->
      {@const tirMetrics = showAverage ? tir90 : tirToday}
      {@const percentages = tirMetrics?.percentages}
      {@const period = showAverage ? stats?.last90Days : stats?.lastDay}
      {@const totalReadings = period?.entryCount ?? 0}

      {#if period?.withheldParts?.includes(StatisticsPart.Glucose)}
        <NotAvailable />
      {:else if percentages && totalReadings > 0}
        {@const inRange = percentages?.target ?? 0}
        {@const veryLow = percentages?.veryLow ?? 0}
        {@const low = percentages?.low ?? 0}
        {@const high = percentages?.high ?? 0}
        {@const veryHigh = percentages?.veryHigh ?? 0}

        <!-- Comparison data: compare today vs 90-day, or 90-day vs itself (no comparison) -->
        {@const comparisonTir = showAverage ? null : (tir90?.percentages?.target ?? null)}
        {@const improvement = comparisonTir !== null ? inRange - comparisonTir : null}

        <!-- Sized by WidgetGrid's @container: vertical while the widgets stack, a bar once they
           share a row. -->
        <div class="mb-2 h-32 @2xl:hidden">
          <LateHydration
            component={TIRStackedChart}
            props={{ percentages, orientation: "vertical", showLabels: true, compact: true }}
          />
        </div>
        <div class="mb-2 hidden h-6 @2xl:block">
          <LateHydration
            component={TIRStackedChart}
            props={{ percentages, orientation: "horizontal", showLabels: false, compact: true }}
          />
        </div>

        <div class="flex items-baseline justify-between gap-2">
          <div class="flex items-baseline gap-2">
            <span class="text-xl font-semibold tabular-nums">
              {wholePercent(inRange)}
            </span>
            <span class="text-xs text-muted-foreground">in range</span>
            {#if improvement !== null && Math.abs(improvement) >= 0.5}
              <span class="text-xs text-muted-foreground tabular-nums">
                {onePlacePercent(improvement, true)} vs 90d
              </span>
            {/if}
          </div>
          <span class="text-xs text-muted-foreground tabular-nums">
            {plural(totalReadings, ["# reading", "# readings"])}
          </span>
        </div>

        <div class="flex justify-between text-xs text-muted-foreground mt-1 tabular-nums">
          <span>Below {wholePercent(veryLow + low)}</span>
          <span>Above {wholePercent(high + veryHigh)}</span>
        </div>
        <ReliabilityBadge
          compact
          reliability={period?.reliability}
          timeZoneUnavailableReason={period?.analytics?.timeZoneUnavailableReason}
        />
      {:else}
        <div class="flex flex-col items-center justify-center text-muted-foreground py-4">
          <p class="text-xs">{showAverage ? "No 90-day data available" : "No data available"}</p>
        </div>
      {/if}
    {:catch error}
      <StatisticsReadFailed
        {error}
        message="Could not load the time in range. Reload the page to try again."
      />
    {/await}
  {/if}
</WidgetCard>
