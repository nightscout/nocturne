<script lang="ts">
  import { Card, CardContent, CardHeader, CardTitle } from "#lib/components/ui/card/index.js";
  import Sunrise from "@lucide/svelte/icons/sunrise";
  import { bgDelta, bgLabel, formatLocale, toDate } from "#lib/utils/formatting.js";
  import { estimated, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import type { SleepDawnPhenomenon } from "#lib/api/index.js";

  interface Props {
    dawnPhenomenon: SleepDawnPhenomenon;
  }

  let { dawnPhenomenon }: Props = $props();

  const timeFormatter = $derived(
    new Intl.DateTimeFormat(formatLocale(), { hour: "2-digit", minute: "2-digit" })
  );

  const windowStart = $derived(toDate(dawnPhenomenon.windowStart));
  const windowEnd = $derived(toDate(dawnPhenomenon.windowEnd));
</script>

<Card>
  <CardHeader>
    <CardTitle class="flex items-center gap-2">
      <Sunrise class="h-5 w-5 text-muted-foreground" />
      Pre-wake change
    </CardTitle>
  </CardHeader>
  <CardContent class="space-y-3">
    {#if windowStart && windowEnd}
      <p class="text-sm text-muted-foreground tabular-nums">
        {timeFormatter.format(windowStart)}–{timeFormatter.format(windowEnd)}
      </p>
    {/if}
    <p class="text-lg font-medium tabular-nums">
      Trough
      {shownGlucose(dawnPhenomenon.troughBg ?? 0, dawnPhenomenon.troughOutsideSensorRange)} &rarr;
      peak {shownGlucose(dawnPhenomenon.peakBg ?? 0, dawnPhenomenon.peakOutsideSensorRange)}
    </p>
    <div class="grid grid-cols-2 gap-4 text-sm">
      <div>
        <div class="text-muted-foreground">Net change</div>
        <div class="font-medium tabular-nums">
          {estimated(bgDelta(dawnPhenomenon.deltaBg ?? 0, true), dawnPhenomenon.changeIsEstimate)}
          {bgLabel()}
        </div>
      </div>
      <div>
        <div class="text-muted-foreground">Rate of climb</div>
        <div class="font-medium tabular-nums">
          {estimated(
            bgDelta(dawnPhenomenon.rateOfClimbPerHour ?? 0, true),
            dawnPhenomenon.changeIsEstimate
          )}
          {bgLabel()}/h
        </div>
      </div>
    </div>
  </CardContent>
</Card>
