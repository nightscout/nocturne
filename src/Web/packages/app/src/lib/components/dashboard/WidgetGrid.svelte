<script lang="ts">
  import { WidgetId } from "@nocturne/api-client";
  import {
    MAX_TOP_WIDGETS,
    knownTopWidgets,
    loadTopWidget,
    topWidgetPlaceholder,
  } from "./widget-registry";
  import type { ChartJoin } from "./chart-join.svelte.js";
  import CurrentGlucoseField from "./CurrentGlucoseField.svelte";
  import StickyGlucoseField from "./StickyGlucoseField.svelte";
  import CurrentGlucoseWidget from "./widgets/CurrentGlucoseWidget.svelte";
  import TddWidget from "./widgets/TddWidget.svelte";
  import TirChartWidget from "./widgets/TirChartWidget.svelte";
  import WidgetCard from "./widgets/WidgetCard.svelte";
  import WidgetPlaceholder from "./widgets/WidgetPlaceholder.svelte";
  import { Card } from "#lib/components/ui/card/index.js";
  import { coachmark } from "@nocturne/coach";
  import { coachFor } from "#lib/coach-marks/copy.svelte.js";

  interface Props {
    /** Ordered list of widget IDs to display */
    widgets: WidgetId[];
    /** Maximum number of widgets to show (default 3) */
    maxWidgets?: number;
    /**
     * Shows Current glucose as the field that the chart below continues, with no edge between the
     * two. Give it only while that widget is the last one.
     */
    join?: ChartJoin;
  }

  let { widgets, maxWidgets = MAX_TOP_WIDGETS, join }: Props = $props();

  /** The field takes the columns that a shorter row leaves empty. */
  const FREE_COLUMNS: Record<number, string> = {
    1: "@2xl:col-span-3",
    2: "@2xl:col-span-2",
  };
  /** The card does not cut its corners off, for the bar to leave it. */
  const CORNERS: Record<number, string> = {
    1: "rounded-t-[calc(var(--radius-xl)-1px)]",
    2: "@2xl:rounded-tr-[calc(var(--radius-xl)-1px)]",
    3: "@2xl:rounded-tr-[calc(var(--radius-xl)-1px)]",
  };

  const displayWidgets = $derived(knownTopWidgets(widgets).slice(0, maxWidgets));
</script>

<Card size="flush" joins={join && "next"} class="@container {join ? 'relative z-30' : ''}">
  <div
    class="grid grid-cols-1 divide-y divide-border @2xl:grid-cols-3 @2xl:divide-x @2xl:divide-y-0"
  >
    {#each displayWidgets as widgetId (widgetId)}
      {#if widgetId === WidgetId.BgDelta && join}
        <StickyGlucoseField
          {join}
          class={[FREE_COLUMNS[displayWidgets.length], CORNERS[displayWidgets.length]]}
          data-testid="current-glucose-field"
          {@attach join.attachField}
          {@attach coachmark([coachFor("quick-tour.current-bg"), coachFor("share-tour.reading")])}
        >
          <CurrentGlucoseField {join} />
        </StickyGlucoseField>
      {:else if widgetId === WidgetId.BgDelta}
        <!-- The default widgets are imported with the grid, so the server renders their values. -->
        <CurrentGlucoseWidget />
      {:else if widgetId === WidgetId.TirChart}
        <TirChartWidget />
      {:else if widgetId === WidgetId.Tdd}
        <TddWidget />
      {:else}
        {#await loadTopWidget(widgetId)}
          <WidgetPlaceholder shape={topWidgetPlaceholder(widgetId)} />
        {:then WidgetComponent}
          <WidgetComponent />
        {:catch}
          <!-- A dynamic import fails on a stale chunk after a deploy. Without a
               catch the slot renders nothing, forever, with no trace of why. -->
          <WidgetCard title="Widget unavailable">
            <p class="text-muted-foreground text-xs">
              This widget could not be loaded. Reload the page to try again.
            </p>
          </WidgetCard>
        {/await}
      {/if}
    {/each}
  </div>
</Card>
