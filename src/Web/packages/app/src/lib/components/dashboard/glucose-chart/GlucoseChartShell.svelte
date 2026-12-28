<!--
  The chart package's shell with the app's words, time format, units and range palette
  preferences and print state, so a page composing its own tracks passes only the data.
-->
<script lang="ts">
  import type { ComponentProps } from "svelte";
  import { GlucoseChartShell, type ChartDataView } from "@nocturne/charts";
  import {
    glucoseUnits as glucoseUnitsPreference,
    glucoseRangePalette,
    type GlucoseUnits,
  } from "#lib/stores/appearance-store.svelte.js";
  import { chartFormat, getUnitLabel } from "#lib/utils/formatting.js";
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";
  import { PrintMode } from "#lib/components/charts/print/print-mode.svelte.js";
  import { glucoseChartLabels } from "./chart-labels.svelte";

  type Props = Omit<
    ComponentProps<typeof GlucoseChartShell>,
    "view" | "glucoseUnits" | "labels" | "format" | "printing"
  > & {
    /**
     * `basalMayBeHidden` of the viewer. The server renders this outside the app, so it cannot read
     * it.
     */
    basalHidden?: boolean;
    engine: ChartDataView;
    /** Units the chart's glucose values are written in. Unset means the viewer's preference. */
    glucoseUnits?: GlucoseUnits;
  };

  let { engine, glucoseUnits, rangePalette, basalHidden, ...rest }: Props = $props();

  const print = new PrintMode();
  const zone = getRecordZone();
  const units = $derived(glucoseUnits ?? glucoseUnitsPreference.current);
</script>

<ChartSummary text={`Line chart of glucose over time, in ${getUnitLabel(units)}.`} />
<GlucoseChartShell
  view={engine}
  glucoseUnits={units}
  rangePalette={rangePalette ?? glucoseRangePalette.current}
  labels={glucoseChartLabels(basalHidden)}
  format={{ ...chartFormat(), timeZone: zone.current }}
  printing={print.active}
  {...rest}
/>
