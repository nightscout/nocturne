<script lang="ts">
  import { WidgetId } from "@nocturne/api-client";
  import {
    MAX_TOP_WIDGETS,
    knownTopWidgets,
    loadTopWidget,
    topWidgetPlaceholder,
  } from "./widget-registry";
  import CurrentGlucoseWidget from "./widgets/CurrentGlucoseWidget.svelte";
  import WidgetCard from "./widgets/WidgetCard.svelte";
  import WidgetPlaceholder from "./widgets/WidgetPlaceholder.svelte";
  import { Card } from "#lib/components/ui/card/index.js";

  interface Props {
    /** Ordered list of widget IDs to display */
    widgets: WidgetId[];
    /** Maximum number of widgets to show (default 3) */
    maxWidgets?: number;
  }

  let { widgets, maxWidgets = MAX_TOP_WIDGETS }: Props = $props();

  const displayWidgets = $derived(knownTopWidgets(widgets).slice(0, maxWidgets));
</script>

<Card size="flush" class="@container">
  <div
    class="grid grid-cols-1 divide-y divide-border @2xl:grid-cols-3 @2xl:divide-x @2xl:divide-y-0"
  >
    {#each displayWidgets as widgetId (widgetId)}
      {#if widgetId === WidgetId.BgDelta}
        <!-- Imported with the grid, so the server renders the reading. -->
        <CurrentGlucoseWidget />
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
