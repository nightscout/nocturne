<script lang="ts">
  import { PeopleColumn, type TenantOverviewItem } from "@nocturne/api-client";
  import {
    formatInsulinDisplay,
    relativeAge,
    toDate,
    typedPercent,
  } from "#lib/utils/formatting.js";
  import Lock from "@lucide/svelte/icons/lock";
  import PersonAlerts from "./PersonAlerts.svelte";
  import PersonCell from "./PersonCell.svelte";
  import PersonGlucose from "./PersonGlucose.svelte";
  import PersonTrace from "./PersonTrace.svelte";
  import PersonTrackers from "./PersonTrackers.svelte";
  import ReadingAge from "./ReadingAge.svelte";
  import { getReadState, isShownAsCurrent, serverNow } from "./read-state.js";
  import { ROW_GRID, ROW_ITEM } from "./row-grid.js";

  interface Props {
    person: TenantOverviewItem;
    /** The columns after the person, in the table's order. */
    columns: readonly PeopleColumn[];
  }

  const { person, columns }: Props = $props();

  const read = getReadState();
  const notCurrent = $derived(!isShownAsCurrent(person, read));
  const therapy = $derived(person.therapy);
  const iob = $derived(therapy?.iobKnown && therapy.iob != null ? therapy.iob : null);
  const cob = $derived(therapy?.cobKnown && therapy.cob != null ? therapy.cob : null);
  const reservoirUnits = $derived(person.devices?.reservoirUnits);
  const batteryPercent = $derived(person.devices?.pumpBatteryPercent);
</script>

{#snippet pumpAge(at: Date | string | undefined)}
  {@const levelAt = toDate(at)}
  {#if levelAt}
    <span class="text-xs text-muted-foreground" data-testid="pump-age">
      {relativeAge(levelAt, { now: serverNow(read) })}
    </span>
  {/if}
{/snippet}

{#snippet onBoard(label: string, value: string | null, testid: string)}
  <!--
    Below the grid the headings are hidden, so the figure carries its own label and an empty one takes no place. A
    figure beside a reading that is not current is dimmed, as the person's panel dims it (PersonStatusLine).
  -->
  <div
    role="cell"
    class="items-baseline gap-1 text-sm tabular-nums @2xl:flex {value == null
      ? 'hidden'
      : 'flex'} {notCurrent ? 'opacity-60' : ''}"
    data-testid={testid}
  >
    {#if therapy == null}
      <span
        role="img"
        title="You do not have access to this person's treatments"
        aria-label="You do not have access to this person's treatments"
        class="relative inline-flex self-center text-muted-foreground"
      >
        <Lock class="size-4" aria-hidden="true" />
      </span>
    {:else if value != null}
      <span class="text-xs text-muted-foreground @2xl:hidden">{label}</span>
      <span>{value}</span>
    {/if}
  </div>
{/snippet}

<div
  role="row"
  class="{ROW_ITEM} flex flex-wrap items-center gap-x-3 gap-y-1 {ROW_GRID}"
  data-row={person.slug}
>
  <div role="rowheader" class="min-w-0 basis-full @2xl:basis-auto">
    <PersonCell {person} alerts={!columns.includes(PeopleColumn.Alerts)} alertsLock />
  </div>
  {#each columns as column (column)}
    {#if column === PeopleColumn.Glucose}
      <div role="cell" class="flex items-center gap-2">
        <PersonGlucose {person} size="xs" />
        {#if notCurrent && !columns.includes(PeopleColumn.ReadingAge)}
          <ReadingAge {person} />
        {/if}
      </div>
    {:else if column === PeopleColumn.ReadingAge}
      <div role="cell">
        <ReadingAge {person} />
      </div>
    {:else if column === PeopleColumn.RecentGlucose}
      <div role="cell" class="hidden @4xl:block">
        <PersonTrace {person} class="pointer-events-none h-8 w-full" />
      </div>
    {:else if column === PeopleColumn.Alerts}
      <div role="cell" class="ml-auto flex justify-end @2xl:ml-0">
        <PersonAlerts {person} />
      </div>
    {:else if column === PeopleColumn.Iob}
      {@render onBoard("IOB", iob != null ? `${formatInsulinDisplay(iob)} U` : null, "iob-cell")}
    {:else if column === PeopleColumn.Cob}
      {@render onBoard("COB", cob != null ? `${Math.round(cob)} g` : null, "cob-cell")}
    {:else if column === PeopleColumn.Reservoir}
      <div
        role="cell"
        class="hidden flex-col text-sm tabular-nums @2xl:flex"
        data-testid="pump-cell"
      >
        {#if reservoirUnits != null}
          <span>{Math.round(reservoirUnits)} U</span>
          {@render pumpAge(person.devices?.reservoirAt)}
        {/if}
      </div>
    {:else if column === PeopleColumn.PumpBattery}
      <div
        role="cell"
        class="hidden flex-col text-sm tabular-nums @2xl:flex"
        data-testid="pump-battery-cell"
      >
        {#if batteryPercent != null}
          <span>{typedPercent(batteryPercent)}</span>
          {@render pumpAge(person.devices?.pumpBatteryAt)}
        {/if}
      </div>
    {:else if column === PeopleColumn.Trackers}
      <div role="cell" class="hidden min-w-0 @2xl:block" data-testid="trackers-cell">
        <PersonTrackers {person} />
      </div>
    {/if}
  {/each}
</div>
