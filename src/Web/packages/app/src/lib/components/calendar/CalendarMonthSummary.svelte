<script lang="ts">
  import { bgText, onePlacePercent } from "#lib/utils/formatting.js";
  import SensorRangeNote from "#lib/components/reports/SensorRangeNote.svelte";
  import type { GlucoseUnits } from "#lib/utils/formatting.js";
  import BasalScheduleNote from "#lib/components/reports/BasalScheduleNote.svelte";
  import { NotAvailable } from "#lib/components/shared/index.js";
  import { dayTreatments } from "#lib/utils/access-text.svelte.js";
  import type { PunchCardMonthSummary } from "#lib/api/index.js";

  interface Props {
    monthSummary?: PunchCardMonthSummary;
    units: GlucoseUnits;
    unitLabel: string;
    /** The viewer's access leaves out the insulin and carbs. */
    treatmentsWithheld?: boolean;
  }

  let { monthSummary, units, unitLabel, treatmentsWithheld = false }: Props = $props();
</script>

{#if (monthSummary?.totalReadings ?? 0) > 0}
  <div class="@container mt-4 pt-4 border-t">
    <div class="grid grid-cols-2 @lg:grid-cols-4 gap-4">
      <div class="text-center">
        <div class="text-2xl font-bold text-glucose-in-range-text">
          {onePlacePercent(monthSummary?.inRangePercent ?? 0)}
        </div>
        <div class="text-sm text-muted-foreground">Avg TIR</div>
      </div>
      <div class="text-center">
        <div class="text-2xl font-bold">
          {bgText(monthSummary?.avgGlucose ?? 0, units)}
          <span class="text-sm font-normal text-muted-foreground">
            {unitLabel}
          </span>
        </div>
        <div class="text-sm text-muted-foreground">Avg glucose</div>
      </div>
      {#if treatmentsWithheld}
        <NotAvailable parts={dayTreatments()} class="col-span-2 self-center py-0 text-sm" />
      {:else}
        <div class="text-center">
          <div class="text-2xl font-bold">
            {monthSummary?.avgDailyCarbs != null
              ? `${monthSummary.avgDailyCarbs.toFixed(0)}g`
              : /* @wc-include */ "n/a"}
          </div>
          <div class="text-sm text-muted-foreground">Avg daily carbs</div>
        </div>
        <div class="text-center">
          <div class="text-2xl font-bold">
            {monthSummary?.tdd != null
              ? `${monthSummary.tdd.toFixed(1)}U`
              : /* @wc-include */ "n/a"}
          </div>
          <div class="text-sm text-muted-foreground">Avg TDD</div>
          <BasalScheduleNote
            hours={monthSummary?.basalScheduleMissingHours}
            withheldHours={monthSummary?.basalScheduleWithheldHours}
          />
        </div>
      {/if}
    </div>
    <SensorRangeNote share={monthSummary?.outsideSensorRange} class="mt-4 text-center" />
  </div>
{/if}
