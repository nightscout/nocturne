<script lang="ts">
  import BasalScheduleNote from "#lib/components/reports/BasalScheduleNote.svelte";
  import { formatNumericDate } from "#lib/utils/formatting.js";
  import { plural } from "#lib/utils/plural.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Separator } from "#lib/components/ui/separator/index.js";
  import Calendar from "@lucide/svelte/icons/calendar";
  import Info from "@lucide/svelte/icons/info";
  import ArrowRight from "@lucide/svelte/icons/arrow-right";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import HelpCircle from "@lucide/svelte/icons/circle-question-mark";
  import Clock from "@lucide/svelte/icons/clock";
  import Gauge from "@lucide/svelte/icons/gauge";
  import BasalRatePercentileChart from "#lib/components/reports/BasalRatePercentileChart.svelte";
  import InsulinDeliveryChart from "#lib/components/reports/InsulinDeliveryChart.svelte";
  import ReportsSkeleton from "#lib/components/reports/ReportsSkeleton.svelte";
  import FigureStrip from "#lib/components/reports/FigureStrip.svelte";
  import TimeZoneNote from "#lib/components/reports/TimeZoneNote.svelte";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { getBasalAnalysisReport, getHourlyDeliveryReport } from "#lib/api/reports.remote.js";
  import { PrintMode } from "#lib/components/charts/print/print-mode.svelte.js";

  const print = new PrintMode();

  interface Props {
    range: { from: string; to: string };
    dateInfo: { from: Date; to: Date; dayCount: number };
  }
  let { range, dateInfo }: Props = $props();

  // Query instances are created once per component instance (the parent remounts
  // this component via {#key} when the date range changes). Creating a query
  // inside $derived and polling .loading/.current can strand the resolved
  // response on a superseded instance (sveltejs/kit#14915), leaving .loading
  // stuck at true and the page blank. Component-level instances avoid the race.
  const sent = documentAnswers();
  const hourlyDeliveryQuery = sent.over("getHourlyDeliveryReport", getHourlyDeliveryReport)(range);
  const analysisQuery = sent.over("getBasalAnalysisReport", getBasalAnalysisReport)(range);

  const hourlyDelivery = $derived(hourlyDeliveryQuery.current);

  const basalStats = $derived.by(() => {
    const s = analysisQuery.current?.stats;
    return {
      count: s?.count ?? 0,
      avgRate: s?.avgRate ?? 0,
      minRate: s?.minRate ?? 0,
      maxRate: s?.maxRate ?? 0,
      totalDelivered: s?.totalDelivered ?? 0,
      totalDeliveredPerDay: s?.totalDeliveredPerDay ?? 0,
    };
  });

  const tempBasalInfo = $derived.by(() => {
    const t = analysisQuery.current?.tempBasalInfo;
    return {
      total: t?.total ?? 0,
      perDay: t?.perDay ?? 0,
      highTemps: t?.highTemps ?? 0,
      lowTemps: t?.lowTemps ?? 0,
      zeroTemps: t?.zeroTemps ?? 0,
    };
  });

  const hourlyPercentiles = $derived(analysisQuery.current?.hourlyPercentiles ?? []);

  const timeZoneReason = $derived(
    analysisQuery.current?.timeZoneUnavailableReason ?? hourlyDelivery?.timeZoneUnavailableReason
  );
</script>

{#snippet explanation()}
  <Card variant="info">
    <CardHeader class="pb-3">
      <CardTitle class="flex items-center gap-2 text-base">
        <HelpCircle class="h-5 w-5 text-info" />
        Understanding this report
      </CardTitle>
    </CardHeader>
    <CardContent size="sm" class="space-y-2">
      <p>
        This report shows how your <strong>basal (background) insulin delivery</strong>
        varies throughout the day. The percentile chart shows your typical patterns:
      </p>
      <ul class="list-inside list-disc space-y-1 pl-2 text-muted-foreground">
        <li>
          The <strong>median line</strong>
          shows your most common basal rate at each hour
        </li>
        <li>
          The <strong>shaded bands</strong>
          show the range of variation (10th-90th percentile)
        </li>
        <li>Wider bands mean the delivered rate varied more at that hour</li>
      </ul>
    </CardContent>
  </Card>
{/snippet}

{#if hourlyDeliveryQuery.error || analysisQuery.error}
  <div class="@container">
    <Card variant="destructive">
      <CardHeader>
        <CardTitle variant="destructive" class="flex items-center gap-2 text-base">
          <Info class="h-5 w-5" />
          Error loading basal analysis
        </CardTitle>
      </CardHeader>
      <CardContent variant="muted">
        {String(hourlyDeliveryQuery.error ?? analysisQuery.error)}
      </CardContent>
    </Card>
  </div>
{:else if !hourlyDeliveryQuery.current}
  <ReportsSkeleton />
{:else}
  <div class="@container space-y-8">
    <div class="space-y-4">
      <div class="flex flex-wrap items-center justify-between gap-4 print:hidden">
        <div>
          <p class="text-muted-foreground">
            Understand your background insulin delivery patterns over time
          </p>
        </div>
        <div class="flex items-center gap-2">
          <Button href="/reports/insulin-delivery" variant="outline" size="sm">
            Insulin delivery
            <ArrowRight class="h-4 w-4" />
          </Button>
        </div>
      </div>

      <div class="flex flex-wrap items-center gap-2 text-sm text-muted-foreground print:hidden">
        <Calendar class="h-4 w-4" />
        <span>{formatNumericDate(dateInfo.from)} – {formatNumericDate(dateInfo.to)}</span>
        <span class="text-muted-foreground/50">•</span>
        <span>{plural(dateInfo.dayCount, ["# day", "# days"])}</span>
        <span class="text-muted-foreground/50">•</span>
        <span>{plural(basalStats.count, ["# basal event", "# basal events"])}</span>
      </div>
    </div>

    {#if !print.active}{@render explanation()}{/if}

    <FigureStrip
      figures={[
        {
          label: "Avg rate",
          value: basalStats.count > 0 ? basalStats.avgRate.toFixed(2) : "--",
          unit: "U/hr",
        },
        {
          label: "Total basal",
          value: basalStats.count > 0 ? basalStats.totalDelivered.toFixed(1) : "--",
          // @wc-include
          unit: "units delivered",
        },
        {
          label: "Temp basals",
          value: tempBasalInfo.perDay.toFixed(1),
          // @wc-include
          unit: "per day avg",
        },
        {
          label: "High / low",
          value: `${tempBasalInfo.highTemps} / ${tempBasalInfo.lowTemps}`,
          // @wc-include
          unit: "temp basals",
        },
      ]}
    />

    <BasalScheduleNote
      hours={analysisQuery.current?.basalScheduleMissingHours}
      withheldHours={analysisQuery.current?.basalScheduleWithheldHours}
      class="text-sm"
    />

    {#if timeZoneReason}
      <p class="text-sm text-muted-foreground">
        <TimeZoneNote reason={timeZoneReason}>
          This report cannot show basal rates or insulin delivery by hour of day.
        </TimeZoneNote>
      </p>
    {/if}

    <Card>
      <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <Gauge class="h-5 w-5 text-muted-foreground" />
          Basal rate percentile chart
        </CardTitle>
        <CardDescription>
          Your typical basal delivery pattern across 24 hours (like an AGP for basal rates)
        </CardDescription>
      </CardHeader>
      <CardContent>
        <BasalRatePercentileChart data={hourlyPercentiles} loading={analysisQuery.loading} />
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <Clock class="h-5 w-5 text-muted-foreground" />
          Average hourly basal delivery
        </CardTitle>
        <CardDescription>Average basal insulin delivered per hour of the day</CardDescription>
      </CardHeader>
      <CardContent>
        <InsulinDeliveryChart delivery={hourlyDelivery} showStacked={false} />
      </CardContent>
    </Card>

    {#if basalStats.count > 0}
      <Card>
        <CardHeader>
          <CardTitle class="flex items-center gap-2">
            <Info class="h-5 w-5 text-muted-foreground" />
            Basal insights
          </CardTitle>
        </CardHeader>
        <CardContent>
          <div class="divide-y divide-border">
            <div class="py-3 first:pt-0">
              <h4 class="font-medium">Basal rate range</h4>
              <p class="text-sm text-muted-foreground">
                Your basal rates ranged from
                <strong>{basalStats.minRate.toFixed(2)} U/hr</strong>
                to <strong>{basalStats.maxRate.toFixed(2)} U/hr</strong>.
              </p>
            </div>

            <div class="py-3">
              <h4 class="font-medium">Temp basal activity</h4>
              <p class="text-sm text-muted-foreground">
                {#if tempBasalInfo.perDay > 0}
                  <strong class="tabular-nums">{tempBasalInfo.perDay.toFixed(1)}</strong>
                  temp basals per day on average.
                {:else}
                  No temp basal activity recorded in this period.
                {/if}
              </p>
            </div>

            {#if tempBasalInfo.zeroTemps > 0}
              <div class="py-3">
                <h4 class="font-medium">Suspend/zero temp basals</h4>
                <p class="text-sm text-muted-foreground">
                  <strong>{tempBasalInfo.zeroTemps}</strong>
                  {plural(tempBasalInfo.zeroTemps, [
                    "zero or suspend temp basal was recorded.",
                    "zero or suspend temp basals were recorded.",
                  ])}
                </p>
              </div>
            {/if}

            <div class="py-3 last:pb-0">
              <h4 class="font-medium">Daily basal insulin</h4>
              <p class="text-sm text-muted-foreground">
                Average of <strong>{basalStats.totalDeliveredPerDay.toFixed(1)} units</strong> of
                basal insulin delivered per day over this
                {analysisQuery.current?.windowDays ?? dateInfo.dayCount}-day period.
              </p>
            </div>
          </div>
        </CardContent>
      </Card>
    {/if}

    {#if print.active}{@render explanation()}{/if}

    <Separator class="print:hidden" />
    <div class="flex flex-wrap items-center justify-center gap-2 print:hidden">
      <Button href="/reports" variant="outline" size="sm">
        <ArrowLeft class="h-4 w-4" />
        All reports
      </Button>
      <Button href="/reports/insulin-delivery" size="sm">
        Insulin delivery report
        <ArrowRight class="h-4 w-4" />
      </Button>
      <Button href="/reports/treatments" variant="outline" size="sm">Treatment log</Button>
    </div>

    <div class="space-y-1 text-center text-xs text-muted-foreground">
      <p class="print:hidden">
        Report generated from
        {plural(basalStats.count, ["# basal event", "# basal events"])} between
        {formatNumericDate(dateInfo.from)} and {formatNumericDate(dateInfo.to)}
      </p>
      <p class="text-muted-foreground/60">
        This report is for informational purposes only. Always consult your healthcare provider for
        medical advice.
      </p>
    </div>
  </div>
{/if}
