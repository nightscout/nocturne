<script lang="ts">
  import { GlucoseChartCard } from "#lib/components/dashboard/glucose-chart/index.js";
  import { getChartData } from "#lib/api/chart-data.remote.js";
  import { getReportRange } from "#lib/api/reports.remote.js";
  import { requireDateParamsContext } from "#lib/hooks/date-params.svelte.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { setRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import TimeZoneLine from "#lib/components/shared/TimeZoneLine.svelte";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { onDestroy } from "svelte";
  import { createLegendState } from "@nocturne/charts";
  import { chartShowUnsmoothed } from "#lib/stores/appearance-store.svelte.js";
  import { PrintMode } from "#lib/components/charts/print/print-mode.svelte.js";
  import {
    getReportPrintContext,
    setReportPrintMeta,
    setReportPrintPreparation,
  } from "#lib/components/reports/print/report-print.svelte.js";
  import {
    printsAsWeeks,
    readPrintedWeeks,
    type PrintedWeek,
  } from "#lib/components/reports/readings/printed-weeks.js";
  import { endOfDay, startOfDay } from "#lib/utils/date-range.js";
  import { formatMediumDateRange } from "#lib/utils/formatting.js";

  // Get shared date params from context (set by reports layout)
  // Default: 7 days for day-by-day readings view
  const reportsParams = requireDateParamsContext(7);
  setRecordZone(reportTimeZone);

  const sent = documentAnswers();
  const readRange = sent.over("getReportRange", getReportRange);
  const readChartData = sent.over("getChartData", getChartData);

  // GlucoseChartCard self-fetches its own data; this page only supplies the range,
  // read in the patient's zone by the server.
  const rangeResource = contextResource(
    () => readRange({ from: reportsParams.fromDay, to: reportsParams.toDay }),
    { errorTitle: "Error Loading Readings" }
  );
  // A forecast belongs to a range that reaches today, which the server decides beside the range.
  const reachesToday = $derived(rangeResource.current?.reachesToday ?? false);
  const dateRange = $derived(
    rangeResource.current
      ? { from: rangeResource.current.startDate, to: rangeResource.current.endDate }
      : undefined
  );

  const legend = createLegendState(chartShowUnsmoothed);
  const heightClass = "h-[400px] @md:h-[450px] print:h-[400px]";

  setReportPrintMeta(() => ({ orientation: "landscape" }));

  const print = new PrintMode();
  const printContext = getReportPrintContext();
  let disposed = false;
  onDestroy(() => (disposed = true));

  let readWeeks = $state.raw<PrintedWeek[]>([]);
  const printsWeeks = $derived(
    printsAsWeeks({ from: reportsParams.fromDay, to: reportsParams.toDay })
  );
  $effect(() => {
    if (!printContext?.printing) readWeeks = [];
  });
  // The browser's own Print command does not wait for these reads, so it prints the screen's chart.
  const printedWeeks = $derived(print.active && printContext?.printing ? readWeeks : []);

  setReportPrintPreparation(async () => {
    readWeeks = [];
    const range = { from: reportsParams.fromDay, to: reportsParams.toDay };
    if (!printsWeeks) return;
    const weeks = await readPrintedWeeks(
      range,
      () => !disposed && range.from === reportsParams.fromDay && range.to === reportsParams.toDay
    );
    if (!weeks) throw new Error("Readings changed before printing");
    readWeeks = weeks;
  });
</script>

<div class="@container relative">
  <TimeZoneLine />
  {#if printsWeeks && printedWeeks.length === 0}
    <p class="hidden print:block">
      This is the full period on one chart. For one chart for each 7 days, select “Print or save
      PDF” in the report's menu.
    </p>
  {/if}
  {#if dateRange}
    <!-- Out of sight, not removed, while the weeks print: it keeps its readings, its zoom and a width to draw in. -->
    <div class={{ "invisible absolute inset-x-0 h-0 overflow-hidden": printedWeeks.length > 0 }}>
      <GlucoseChartCard
        {dateRange}
        {legend}
        showPredictions={reachesToday}
        {readChartData}
        {heightClass}
      />
    </div>
  {/if}
  {#each printedWeeks as week (week.days.from)}
    <div class="mb-6" data-testid="printed-week">
      <GlucoseChartCard
        title={formatMediumDateRange(startOfDay(week.days.from), endOfDay(week.days.to))}
        dateRange={week.dateRange}
        {legend}
        showPredictions={false}
        initialChartData={week.chart}
        {heightClass}
      />
    </div>
  {/each}
</div>
