<!--
  The top widget grid as it stands while its widgets' chunks load: each slot holds its placeholder,
  at the size the widget will take, and the Current glucose widget has not yet attached the reading's
  mark.
-->
<script lang="ts">
  import type { WidgetId } from "@nocturne/api-client";
  import { Card } from "#lib/components/ui/card/index.js";
  import WidgetPlaceholder from "#lib/components/dashboard/widgets/WidgetPlaceholder.svelte";
  import {
    MAX_TOP_WIDGETS,
    knownTopWidgets,
    topWidgetPlaceholder,
  } from "#lib/components/dashboard/widget-registry.js";

  let { widgets }: { widgets: WidgetId[]; maxWidgets?: number } = $props();
</script>

<Card size="flush" class="@container" data-testid="widget-grid">
  <div
    class="grid grid-cols-1 divide-y divide-border @2xl:grid-cols-3 @2xl:divide-x @2xl:divide-y-0"
  >
    {#each knownTopWidgets(widgets).slice(0, MAX_TOP_WIDGETS) as widgetId (widgetId)}
      <WidgetPlaceholder shape={topWidgetPlaceholder(widgetId)} />
    {/each}
  </div>
</Card>
