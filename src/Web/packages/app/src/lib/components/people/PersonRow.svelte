<script lang="ts">
  import type { TenantOverviewItem } from "@nocturne/api-client";
  import { relativeAge, toDate } from "#lib/utils/formatting.js";
  import PersonAlerts from "./PersonAlerts.svelte";
  import PersonCell from "./PersonCell.svelte";
  import PersonGlucose from "./PersonGlucose.svelte";
  import PersonSelect from "./PersonSelect.svelte";
  import PersonTrace from "./PersonTrace.svelte";
  import ReadingAge from "./ReadingAge.svelte";
  import { ROW_GRID, ROW_ITEM } from "./row-grid.js";

  interface Props {
    person: TenantOverviewItem;
  }

  const { person }: Props = $props();

  const reservoirUnits = $derived(person.devices?.reservoirUnits);
  const batteryPercent = $derived(person.devices?.pumpBatteryPercent);
  const snapshotAt = $derived(toDate(person.devices?.snapshotAt));
</script>

{#snippet pumpAge()}
  {#if snapshotAt}
    <span class="text-xs text-muted-foreground" data-testid="pump-age">{relativeAge(snapshotAt)}</span>
  {/if}
{/snippet}

<div
  role="row"
  class="{ROW_ITEM} flex flex-wrap items-center gap-x-3 gap-y-1 {ROW_GRID}"
  data-row={person.slug}
>
  <div role="rowheader" class="min-w-0 basis-full @2xl:basis-auto">
    <PersonSelect {person}>
      <PersonCell {person} class="relative" />
    </PersonSelect>
  </div>
  <div role="cell">
    <PersonGlucose {person} size="xs" />
  </div>
  <div role="cell">
    <ReadingAge {person} />
  </div>
  <div role="cell" class="hidden @4xl:block">
    <PersonTrace {person} class="pointer-events-none h-8 w-full" />
  </div>
  <div role="cell" class="ml-auto flex justify-end @2xl:ml-0">
    <PersonAlerts {person} />
  </div>
  <div role="cell" class="hidden flex-col text-sm tabular-nums @2xl:flex" data-testid="pump-cell">
    {#if reservoirUnits != null}
      <span>{Math.round(reservoirUnits)} U</span>
      {@render pumpAge()}
    {/if}
  </div>
  <div role="cell" class="hidden flex-col text-sm tabular-nums @2xl:flex" data-testid="pump-battery-cell">
    {#if batteryPercent != null}
      <span>{batteryPercent}%</span>
      {@render pumpAge()}
    {/if}
  </div>
</div>
