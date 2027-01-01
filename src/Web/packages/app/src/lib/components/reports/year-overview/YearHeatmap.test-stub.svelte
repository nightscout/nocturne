<script lang="ts">
  import type { DailySummaryDay } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  let {
    year,
    yearData,
    glucoseBands,
    openDay,
    sentinelElement = $bindable(),
  }: {
    year: number;
    yearData: Map<number, DailySummaryDay[]>;
    glucoseBands: readonly number[];
    openDay: (day: string) => void;
    sentinelElement?: HTMLDivElement;
  } = $props();
</script>

<div>
  <div data-year={year} bind:this={sentinelElement}></div>
  <output data-testid={`bands-${year}`}>{glucoseBands.join(",")}</output>
  <output data-testid={`year-${year}`}>
    {JSON.stringify(yearData.get(year) ?? [])}
  </output>
  <Button onclick={() => openDay(`${year}-02-03`)}>Open a day of {year}</Button>
</div>
