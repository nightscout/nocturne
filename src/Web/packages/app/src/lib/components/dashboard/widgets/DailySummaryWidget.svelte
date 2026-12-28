<script lang="ts">
  import WidgetCard from "./WidgetCard.svelte";
  import WidgetStatSkeleton from "./WidgetStatSkeleton.svelte";
  import { tileStatistics } from "../tile-statistics.svelte";
  import StatisticsReadFailed from "./StatisticsReadFailed.svelte";
  import { NotAvailable } from "#lib/components/shared/index.js";
  import { GlycemicVariabilityStatus, StatisticsPart } from "#lib/api/index.js";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { getUnitLabel, bgText, wholePercent } from "#lib/utils/formatting.js";
  import TrendingUp from "@lucide/svelte/icons/trending-up";
  import TrendingDown from "@lucide/svelte/icons/trending-down";
  import Minus from "@lucide/svelte/icons/minus";
  import { plural } from "#lib/utils/plural.js";
  import { shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import SensorRangeNote from "#lib/components/reports/SensorRangeNote.svelte";

  const units = $derived(glucoseUnits.current);
  const unitLabel = $derived(getUnitLabel(units));

  const variability = {
    [GlycemicVariabilityStatus.Stable]: {
      icon: TrendingDown,
      color: "text-success",
      label: "Stable",
    },
    [GlycemicVariabilityStatus.Moderate]: {
      icon: Minus,
      color: "text-muted-foreground",
      label: "Moderate",
    },
    [GlycemicVariabilityStatus.Variable]: {
      icon: TrendingUp,
      color: "text-warning",
      label: "Variable",
    },
  };

  const statistics = tileStatistics();
</script>

<WidgetCard title="Last 24h summary">
  {#if !statistics.current}
    <WidgetStatSkeleton shape="summary" />
  {:else}
    {#await statistics.current}
      <WidgetStatSkeleton shape="summary" />
    {:then stats}
      {@const day = stats?.lastDay}
      {@const basic = day?.analytics?.basicStats}
      {#if day?.withheldParts?.includes(StatisticsPart.Glucose)}
        <NotAvailable />
      {:else if basic && (basic.count ?? 0) > 0}
        {@const gv = day?.analytics?.glycemicVariability}
        {@const status = gv?.coefficientOfVariationStatus
          ? variability[gv.coefficientOfVariationStatus]
          : undefined}
        <div class="space-y-2">
          <div class="flex items-baseline justify-between">
            <div>
              <span class="text-2xl font-bold">
                {bgText(basic.mean ?? 0, units)}
              </span>
              <span class="text-xs text-muted-foreground ml-1">{unitLabel} avg</span>
            </div>
            <div class="text-right">
              <span class="text-lg font-semibold text-glucose-in-range-text">
                {wholePercent(day?.analytics?.timeInRange?.percentages?.target ?? 0)}
              </span>
              <span class="text-xs text-muted-foreground ml-1">TIR</span>
            </div>
          </div>

          <div class="flex justify-between text-xs text-muted-foreground">
            <span>↓ {shownGlucose(basic.min ?? 0, basic.minOutsideSensorRange, units)}</span>
            <span>↑ {shownGlucose(basic.max ?? 0, basic.maxOutsideSensorRange, units)}</span>
          </div>

          {#if status}
            <div class="flex items-center justify-between text-xs">
              <span class="text-muted-foreground">Variability:</span>
              <span class="flex items-center gap-1 {status.color}">
                <status.icon class="h-3 w-3" />
                {status.label} ({wholePercent(gv?.coefficientOfVariation ?? 0)} CV)
              </span>
            </div>
          {/if}

          <div class="text-xs text-muted-foreground text-right">
            {plural(basic.count ?? 0, ["# reading", "# readings"])}
          </div>
          <SensorRangeNote share={day?.analytics?.timeInRange?.outsideSensorRange} />
        </div>
      {:else}
        <div class="flex flex-col items-center justify-center text-muted-foreground py-4">
          <p class="text-xs">No data in the last 24h</p>
        </div>
      {/if}
    {:catch error}
      <StatisticsReadFailed
        {error}
        message="Could not load the daily summary. Reload the page to try again."
      />
    {/await}
  {/if}
</WidgetCard>
