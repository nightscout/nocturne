<script lang="ts">
  import { GlucoseChartCard } from "#lib/components/dashboard/glucose-chart/index.js";
  import { getChartData } from "#lib/api/chart-data.remote.js";
  import { getReportRange } from "#lib/api/reports.remote.js";
  import { requireDateParamsContext } from "#lib/hooks/date-params.svelte.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";

  // Get shared date params from context (set by reports layout)
  // Default: 7 days for day-by-day readings view
  const reportsParams = requireDateParamsContext(7);

  const sent = documentAnswers();
  const readRange = sent.over("getReportRange", getReportRange);

  let opening = true;
  async function readChartData(window: Parameters<typeof getChartData>[0]) {
    const answer = opening
      ? sent.take<Awaited<ReturnType<typeof getChartData>>>("getChartData", window)
      : null;
    // A window the page comes to later is read again: what the document brought can be out of date.
    opening = false;
    return (await answer) ?? getChartData(window);
  }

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
</script>

<div class="@container">
  {#if dateRange}
    <GlucoseChartCard
      {dateRange}
      showPredictions={reachesToday}
      {readChartData}
      heightClass="h-[400px] @md:h-[450px] print:h-[620px]"
    />
  {/if}
</div>
