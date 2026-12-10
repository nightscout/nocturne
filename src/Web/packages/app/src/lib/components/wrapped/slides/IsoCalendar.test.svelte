<!-- The calendar skyline in a box the size of a phone's plot area, for a test to watch it grow. -->
<script lang="ts">
  import type { WrappedDay } from "@nocturne/api-client";
  import IsoCalendar from "./IsoCalendar.svelte";

  let {
    days,
    onphase,
  }: { days: readonly WrappedDay[]; onphase?: (phase: number) => void } =
    $props();
</script>

<div class="relative h-[420px] w-[360px]">
  <IsoCalendar {days} {onphase} />
</div>
