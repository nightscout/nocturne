<script lang="ts">
  import {
    formatDateTimeCompact,
    formatNumericDate,
    onePlacePercent,
    typedPercent,
    wholePercent,
  } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import BatteryCharging from "@lucide/svelte/icons/battery-charging";
  import BatteryFull from "@lucide/svelte/icons/battery-full";
  import BatteryLow from "@lucide/svelte/icons/battery-low";
  import BatteryMedium from "@lucide/svelte/icons/battery-medium";
  import BatteryWarning from "@lucide/svelte/icons/battery-warning";
  import Calendar from "@lucide/svelte/icons/calendar";
  import Clock from "@lucide/svelte/icons/clock";
  import Zap from "@lucide/svelte/icons/zap";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import type { BatteryStatistics, ChargeCycle, BatteryReading } from "#lib/api/index.js";
  import { getBatteryReportData } from "#lib/api/battery.remote.js";
  import { requireDateParamsContext } from "#lib/hooks/date-params.svelte.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import TimeZoneLine from "#lib/components/shared/TimeZoneLine.svelte";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";
  import { EmptyState } from "#lib/components/shared/index.js";
  import { batteryArtwork } from "#lib/watercolour-icons.js";

  // Get shared date params from context (set by reports layout)
  // Default: 7 days is good for battery analysis (typical charge cycle period)
  const reportsParams = requireDateParamsContext(7);

  let selectedDevice = $state<string | null>(null);

  const readBatteryReport = documentAnswers().over("getBatteryReportData", getBatteryReportData);
  const batteryResource = contextResource(
    () =>
      readBatteryReport({
        device: selectedDevice,
        from: reportsParams.fromDay,
        to: reportsParams.toDay,
        cycleLimit: 50,
      }),
    { errorTitle: "Error loading battery report" }
  );

  const statistics = $derived<BatteryStatistics[]>(batteryResource.current?.statistics ?? []);
  const cycles = $derived<ChargeCycle[]>(batteryResource.current?.cycles ?? []);
  const readings = $derived<BatteryReading[]>(batteryResource.current?.readings ?? []);

  function fetchData() {
    batteryResource.refresh();
  }

  const formatDuration = (minutes?: number | null) =>
    minutes ? formatMinutesDuration(minutes) : "N/A";

  function formatDateShort(mills?: number | null): string {
    return mills ? formatDateTimeCompact(mills, reportTimeZone()) : "Unknown";
  }

  /** Icon for each `level` bucket the API serves (0, 25, 50, 75, 100). */
  const LEVEL_ICONS: Record<number, typeof BatteryFull> = {
    100: BatteryFull,
    75: BatteryMedium,
    50: BatteryMedium,
    25: BatteryLow,
  };

  function getBatteryIconComponent(level: number | undefined, isCharging: boolean | undefined) {
    if (isCharging) return BatteryCharging;
    return LEVEL_ICONS[level ?? 0] ?? BatteryWarning;
  }

  function extractDeviceName(device: string | undefined): string {
    if (!device) return "Unknown";
    if (device.includes("://")) {
      return device.split("://")[1] || device;
    }
    return device;
  }

  const allDevices = $derived([...new Set(statistics.map((s) => s.device ?? ""))]);
  const displayedStats = $derived(
    selectedDevice ? statistics.filter((s) => s.device === selectedDevice) : statistics
  );
</script>

{#if batteryResource.current}
  <div class="@container space-y-6">
    <div class="flex flex-col gap-3 @lg:flex-row @lg:items-center @lg:justify-between print:hidden">
      <div>
        <p class="text-muted-foreground">Device battery statistics and charge cycle history</p>
      </div>
      <Button variant="outline" size="sm" onclick={fetchData} class="shrink-0">
        <RefreshCw class="h-4 w-4 mr-2" />
        Refresh
      </Button>
    </div>

    <div
      class="flex flex-wrap items-center gap-x-2 gap-y-1 text-sm text-muted-foreground print:hidden"
    >
      <Calendar class="h-4 w-4" />
      <span>
        {formatNumericDate(reportsParams.startDate)} – {formatNumericDate(reportsParams.endDate)}
      </span>
      <span class="text-muted-foreground/50">•</span>
      <span>{plural(readings.length, ["# reading", "# readings"])}</span>
    </div>

    {#if statistics.length === 0}
      <EmptyState
        art={batteryArtwork}
        variant="card"
        title="No battery data available"
        headingLevel={3}
        body="Battery data is collected from devices that report uploader status. Make sure your CGM uploader app is sending device status data."
      />
    {:else}
      <TimeZoneLine />

      {#if allDevices.length > 1}
        <div class="flex gap-2 flex-wrap print:hidden">
          <Button
            variant={selectedDevice === null ? "default" : "outline"}
            aria-pressed={selectedDevice === null}
            size="sm"
            onclick={() => (selectedDevice = null)}
          >
            All devices
          </Button>
          {#each allDevices as device (device)}
            <Button
              variant={selectedDevice === device ? "default" : "outline"}
              aria-pressed={selectedDevice === device}
              size="sm"
              onclick={() => (selectedDevice = device)}
            >
              {extractDeviceName(device)}
            </Button>
          {/each}
        </div>
      {/if}

      <div class="grid grid-cols-1 @xl:grid-cols-2 @4xl:grid-cols-3 print:grid-cols-2 gap-4">
        {#each displayedStats as stat, i (i)}
          {@const StatIcon = getBatteryIconComponent(stat?.level, stat?.isCharging)}
          <Card>
            <CardHeader class="pb-2">
              <div class="flex flex-wrap items-center justify-between gap-2">
                <div class="flex items-center gap-2">
                  <span class="battery-status" data-status={stat?.status ?? ""}>
                    <StatIcon class="h-5 w-5" />
                  </span>
                  <CardTitle class="text-base">{stat?.displayName}</CardTitle>
                </div>
                <Badge
                  variant={
                    stat?.status === "urgent"
                      ? "destructive"
                      : stat.status === "warn"
                        ? "secondary"
                        : "default"
                  }
                >
                  {stat.display}
                </Badge>
              </div>
            </CardHeader>
            <CardContent class="space-y-4">
              <div class="grid grid-cols-2 gap-2 text-sm">
                <div>
                  <span class="text-muted-foreground">Current:</span>
                  <span class="font-medium ml-1">
                    {stat.currentLevel == null ? "?" : typedPercent(stat.currentLevel)}
                    {#if stat.isCharging}
                      <Zap class="inline h-3 w-3" />
                    {/if}
                  </span>
                </div>
                <div>
                  <span class="text-muted-foreground">Readings:</span>
                  <span class="font-medium ml-1">{stat.readingCount}</span>
                </div>
              </div>

              <Separator />

              <div class="grid grid-cols-2 gap-2 text-sm">
                {#if stat.averageLevel}
                  <div>
                    <span class="text-muted-foreground">Avg level:</span>
                    <span class="font-medium ml-1">
                      {wholePercent(stat.averageLevel)}
                    </span>
                  </div>
                {/if}
                {#if stat.minLevel !== undefined && stat.maxLevel !== undefined}
                  <div>
                    <span class="text-muted-foreground">Range:</span>
                    <span class="font-medium ml-1">
                      {typedPercent(stat.minLevel)} - {typedPercent(stat.maxLevel)}
                    </span>
                  </div>
                {/if}
              </div>

              <Separator />

              <div class="space-y-2">
                <h4 class="text-sm font-medium text-muted-foreground">Charge patterns</h4>
                <div class="grid grid-cols-2 gap-2 text-sm">
                  <div>
                    <span class="text-muted-foreground">Cycles:</span>
                    <span class="font-medium ml-1">{stat.chargeCycleCount}</span>
                  </div>
                  {#if stat.averageDischargeDurationMinutes}
                    <div>
                      <span class="text-muted-foreground">Avg life:</span>
                      <span class="font-medium ml-1">
                        {formatDuration(stat.averageDischargeDurationMinutes)}
                      </span>
                    </div>
                  {/if}
                  {#if stat.longestDischargeDurationMinutes}
                    <div>
                      <span class="text-muted-foreground">Longest:</span>
                      <span class="font-medium ml-1">
                        {formatDuration(stat.longestDischargeDurationMinutes)}
                      </span>
                    </div>
                  {/if}
                  {#if stat.shortestDischargeDurationMinutes}
                    <div>
                      <span class="text-muted-foreground">Shortest:</span>
                      <span class="font-medium ml-1">
                        {formatDuration(stat.shortestDischargeDurationMinutes)}
                      </span>
                    </div>
                  {/if}
                </div>
              </div>

              {#if (stat?.readingCount ?? 0) > 0}
                <Separator />
                <div class="space-y-2">
                  <h4 class="text-sm font-medium text-muted-foreground">Time distribution</h4>
                  <div class="space-y-1">
                    <div class="flex justify-between text-sm">
                      <span>Above 80%</span>
                      <span class="font-medium tabular-nums">
                        {onePlacePercent(stat?.timeAbove80Percent ?? 0)}
                      </span>
                    </div>
                    <div class="h-2 bg-muted rounded-full overflow-hidden forced-colors:border">
                      <div
                        class="h-full bg-success color-key w-(--share)"
                        style:--share="{stat?.timeAbove80Percent ?? 0}%"
                      ></div>
                    </div>
                    <div class="flex justify-between text-sm">
                      <span>30% - 80%</span>
                      <span class="font-medium tabular-nums">
                        {onePlacePercent(stat?.timeBetween30And80Percent ?? 0)}
                      </span>
                    </div>
                    <div class="h-2 bg-muted rounded-full overflow-hidden forced-colors:border">
                      <div
                        class="h-full bg-info color-key w-(--share)"
                        style:--share="{stat?.timeBetween30And80Percent ?? 0}%"
                      ></div>
                    </div>
                    <div class="flex justify-between text-sm">
                      <span>Below 30%</span>
                      <span class="font-medium tabular-nums">
                        {onePlacePercent(stat?.timeBelow30Percent ?? 0)}
                      </span>
                    </div>
                    <div class="h-2 bg-muted rounded-full overflow-hidden forced-colors:border">
                      <div
                        class="h-full bg-warning color-key w-(--share)"
                        style:--share="{stat?.timeBelow30Percent ?? 0}%"
                      ></div>
                    </div>
                  </div>
                </div>
              {/if}

              {#if (stat?.warningEventCount ?? 0) > 0 || (stat?.urgentEventCount ?? 0) > 0}
                <Separator />
                <div class="flex flex-wrap gap-x-4 gap-y-1 text-sm">
                  {#if (stat?.warningEventCount ?? 0) > 0}
                    <div class="flex items-center gap-1 text-warning print:text-foreground">
                      <AlertTriangle class="h-4 w-4" />
                      <span>
                        {plural(stat?.warningEventCount ?? 0, ["# warning", "# warnings"])}
                      </span>
                    </div>
                  {/if}
                  {#if (stat?.urgentEventCount ?? 0) > 0}
                    <div class="flex items-center gap-1 text-destructive print:text-foreground">
                      <AlertTriangle class="h-4 w-4" />
                      <span>{stat?.urgentEventCount ?? 0} critical</span>
                    </div>
                  {/if}
                </div>
              {/if}
            </CardContent>
          </Card>
        {/each}
      </div>

      {#if cycles.length > 0}
        <Card>
          <CardHeader>
            <CardTitle class="flex items-center gap-2">
              <Clock class="h-5 w-5 text-muted-foreground" />
              Recent charge cycles
            </CardTitle>
            <CardDescription>History of battery charge and discharge periods</CardDescription>
          </CardHeader>
          <CardContent>
            <ul class="m-0 list-none divide-y divide-border border-y border-border p-0">
              {#each cycles.slice(0, 10) as cycle (cycle.id)}
                <li
                  class="flex flex-col gap-2 py-3 @md:flex-row @md:items-center @md:justify-between"
                >
                  <div class="space-y-1">
                    <div class="text-sm font-medium">
                      {extractDeviceName(cycle.device)}
                    </div>
                    <div class="text-xs text-muted-foreground tabular-nums">
                      {#if cycle.chargeStartMills}
                        Charged:
                        {formatDateShort(cycle.chargeStartMills)} ({cycle.chargeStartLevel == null
                          ? "?"
                          : typedPercent(cycle.chargeStartLevel)}
                        to
                        {cycle.chargeEndLevel == null ? "?" : typedPercent(cycle.chargeEndLevel)})
                      {/if}
                    </div>
                    {#if cycle.dischargeDurationMinutes}
                      <div class="text-xs text-muted-foreground tabular-nums">
                        Lasted:
                        {formatDuration(cycle.dischargeDurationMinutes)}
                        ({cycle.dischargeStartLevel == null
                          ? "?"
                          : typedPercent(cycle.dischargeStartLevel)}
                        to
                        {cycle.dischargeEndLevel == null
                          ? "?"
                          : typedPercent(cycle.dischargeEndLevel)})
                      </div>
                    {/if}
                  </div>
                  <div class="@md:shrink-0 @md:text-right">
                    {#if cycle.dischargeDurationMinutes}
                      <div class="text-lg font-semibold tabular-nums">
                        {formatDuration(cycle.dischargeDurationMinutes)}
                      </div>
                      <div class="text-xs text-muted-foreground">battery life</div>
                    {:else if cycle.chargeDurationMinutes}
                      <div class="text-lg font-semibold tabular-nums">
                        {formatDuration(cycle.chargeDurationMinutes)}
                      </div>
                      <div class="text-xs text-muted-foreground">charge time</div>
                    {:else}
                      <Badge variant="secondary">In progress</Badge>
                    {/if}
                  </div>
                </li>
              {/each}
            </ul>
          </CardContent>
        </Card>
      {/if}

      <div class="text-center text-xs text-muted-foreground space-y-1">
        <p>
          Data collected from {plural(allDevices.length, ["# device", "# devices"])} over
          {plural(reportsParams.dayCount, ["# day", "# days"])}
        </p>
        <p class="text-muted-foreground/60">
          Battery statistics are calculated from device status reports sent by your uploader app.
        </p>
      </div>
    {/if}
  </div>
{/if}

<style>
  /* Battery status is a backend enum; the colour comes from the theme's status
     vars keyed off data-status. */
  .battery-status {
    color: var(--status-normal);
  }
  .battery-status[data-status="warn"] {
    color: var(--status-warning);
  }
  .battery-status[data-status="urgent"] {
    color: var(--status-critical);
  }
</style>
