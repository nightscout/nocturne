<script lang="ts">
  import { page } from "$app/state";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import Activity from "@lucide/svelte/icons/activity";
  import Clock from "@lucide/svelte/icons/clock";
  import TimeZoneNote from "#lib/components/reports/TimeZoneNote.svelte";
  import type { AidSystemMetrics } from "#lib/api/index.js";
  import { bgRange, wholePercent } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";

  let { metrics }: { metrics: AidSystemMetrics | undefined } = $props();
</script>

<Card>
  <CardHeader>
    <CardTitle class="flex items-center gap-2">
      <Activity class="w-5 h-5" />
      AID system use
    </CardTitle>
    <CardDescription>Automated insulin delivery system metrics</CardDescription>
  </CardHeader>
  <CardContent>
    {#if metrics?.rangeOutsideHistory}
      <p
        class="mb-4 flex items-start gap-2 text-sm text-muted-foreground"
        data-testid="aid-system-use-history-clamp"
      >
        <Clock class="mt-0.5 size-4 shrink-0" />
        <span>
          {plural(metrics.historyWindowHours ?? 0, [
            "The range that you selected ends before the last hour. You can see only the last hour, so this card has no data for this range.",
            "The range that you selected ends before the last # hours. You can see only the last # hours, so this card has no data for this range.",
          ])}
        </span>
      </p>
    {/if}
    {#if metrics?.timeZoneUnavailableReason}
      <p class="mb-4 text-sm text-muted-foreground">
        <TimeZoneNote reason={metrics.timeZoneUnavailableReason}>
          This report counts device use on UTC days.
        </TimeZoneNote>
      </p>
    {/if}
    <div class="grid grid-cols-1 @xs:grid-cols-2 print:grid-cols-3 gap-4 text-sm">
      <div>
        <div class="text-muted-foreground">CGM</div>
        <div class="font-semibold text-lg">{metrics?.cgmDeviceNames ?? "--"}</div>
      </div>
      <div>
        <div class="text-muted-foreground">Pump</div>
        <div class="font-semibold text-lg">{metrics?.pumpDeviceNames ?? "--"}</div>
      </div>
      <div>
        <div class="text-muted-foreground">CGM active</div>
        <div class="font-semibold text-lg">
          {metrics?.cgmActivePercent != null ? wholePercent(metrics.cgmActivePercent) : "--"}
        </div>
      </div>
      <div>
        <div class="text-muted-foreground">AID active</div>
        <div class="font-semibold text-lg">
          {metrics?.aidActivePercent != null ? wholePercent(metrics.aidActivePercent) : "--"}
        </div>
      </div>
      {#if !page.data.isShareHost}
        <div>
          <div class="text-muted-foreground">Target</div>
          <div class="font-semibold text-lg">
            {metrics?.targetLow != null && metrics?.targetHigh != null
              ? bgRange(metrics.targetLow, metrics.targetHigh)
              : "--"}
          </div>
        </div>
      {/if}
      <div>
        <div class="text-muted-foreground">Site changes</div>
        <div class="font-semibold text-lg">
          {metrics?.siteChangeCount != null ? metrics.siteChangeCount : "--"}
        </div>
      </div>
    </div>
  </CardContent>
</Card>
