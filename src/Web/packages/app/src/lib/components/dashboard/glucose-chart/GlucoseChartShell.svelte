<!--
  The chart package's shell with the app's words, time format, units and range palette
  preferences and print state, so a page composing its own tracks passes only the data.
-->
<script lang="ts">
  import { page } from "$app/state";
  import type { ComponentProps } from "svelte";
  import { GlucoseChartShell, type ChartDataView } from "@nocturne/charts";
  import {
    glucoseUnits as glucoseUnitsPreference,
    glucoseRangePalette,
    type GlucoseUnits,
  } from "#lib/stores/appearance-store.svelte.js";
  import { chartFormat, getUnitLabel } from "#lib/utils/formatting.js";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";
  import { PrintMode } from "#lib/components/charts/print/print-mode.svelte.js";
  import { glucoseChartLabels } from "./chart-labels.svelte";

  type Props = Omit<
    ComponentProps<typeof GlucoseChartShell>,
    "view" | "glucoseUnits" | "labels" | "format" | "printing"
  > & {
    engine: ChartDataView;
    /** Units the chart's glucose values are written in. Unset means the viewer's preference. */
    glucoseUnits?: GlucoseUnits;
  };

  let { engine, glucoseUnits, rangePalette, ...rest }: Props = $props();

  const print = new PrintMode();
  const units = $derived(glucoseUnits ?? glucoseUnitsPreference.current);
</script>

<ChartSummary text={`Line chart of glucose over time, in ${getUnitLabel(units)}.`} />
<GlucoseChartShell
  view={engine}
  glucoseUnits={units}
  rangePalette={rangePalette ?? glucoseRangePalette.current}
  labels={glucoseChartLabels(!!page.data.isShareHost)}
  format={chartFormat()}
  printing={print.active}
  {...rest}
/>
