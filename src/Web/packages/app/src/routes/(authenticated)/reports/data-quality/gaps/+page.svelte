<script lang="ts">
  import { resolve } from "$app/paths";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import History from "@lucide/svelte/icons/history";
  import * as Table from "#lib/components/ui/table/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { PrintMode } from "#lib/components/charts/print/print-mode.svelte.js";
  import FigureStrip from "#lib/components/reports/FigureStrip.svelte";
  import { getReportPrintContext } from "#lib/components/reports/print/report-print.svelte.js";
  import { getGlucoseGapsReport } from "#lib/api/reports.remote.js";
  import { requireDateParamsContext } from "#lib/hooks/date-params.svelte.js";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import TimeZoneLine from "#lib/components/shared/TimeZoneLine.svelte";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";
  import { formatDateTimeCompact, percentOrDash } from "#lib/utils/formatting.js";

  const at = (mills: number | undefined) => formatDateTimeCompact(mills, reportTimeZone());

  const PAGE_SIZE = 50;

  const params = requireDateParamsContext(14);

  const readReport = documentAnswers().over("getGlucoseGapsReport", getGlucoseGapsReport);
  const resource = contextResource(() => readReport(params.dateRangeInput), {
    errorTitle: "Error loading gaps and late data",
  });

  const report = $derived(resource.current);
  const gaps = $derived(report?.gaps ?? []);
  const notKnown = $derived(report?.notKnown ?? []);

  const printCtx = getReportPrintContext();
  const print = new PrintMode();
  let shown = $state(PAGE_SIZE);
  const rows = $derived(printCtx?.printing || print.active ? gaps : gaps.slice(0, shown));
</script>

{#if report}
  <div class="@container space-y-6">
    <div class="space-y-3">
      <a
        href={resolve("reports/data-quality")}
        class="inline-flex items-center gap-1 text-sm text-muted-foreground hover:text-foreground print:hidden"
      >
        <ArrowLeft class="h-4 w-4" />
        Data quality
      </a>
      <div class="flex items-center gap-3">
        <div
          class="flex h-10 w-10 shrink-0 items-center justify-center rounded-lg bg-primary/10 print:hidden"
        >
          <History class="h-5 w-5 text-primary" />
        </div>
        <p class="text-muted-foreground">
          A reading is late when it arrives more than {report.lateAfterMinutes} minutes after its
          own time. Late readings count in your statistics, but Nocturne could not show them or use
          them for alerts at the time.
        </p>
      </div>
    </div>

    <TimeZoneLine />

    {#if report.coverageNowPercent == null}
      <p class="rounded-lg border p-6 text-center text-sm text-muted-foreground">
        There are no glucose readings in this period.
      </p>
    {:else}
      <FigureStrip
        figures={[
          {
            label: "Coverage at the time",
            value: percentOrDash(report.coverageAtTheTimePercent, 1),
            valueLabel: report.coverageAtTheTimePercent == null ? "Not known" : undefined,
          },
          { label: "Coverage now", value: percentOrDash(report.coverageNowPercent, 1) },
        ]}
      />

      {#if report.coverageAtTheTimePercent == null}
        <p class="text-sm text-muted-foreground">
          All the readings in this period were imported. Thus Nocturne does not know the coverage at
          the time.
        </p>
      {:else}
        {#if report.knownFromMills != null}
          <p class="text-sm text-muted-foreground">
            Coverage at the time is known from {at(report.knownFromMills)}. Before that, Nocturne
            did not receive readings as they came.
          </p>
        {/if}
        {#if notKnown.length > 0}
          <div class="text-sm text-muted-foreground">
            <p>
              Coverage at the time does not include these periods, because their readings were
              imported:
            </p>
            <ul class="list-disc pl-5">
              {#each notKnown as period (period.startMills)}
                <li>
                  {at(period.startMills)} –
                  {at(period.endMills)}
                </li>
              {/each}
            </ul>
          </div>
        {/if}
      {/if}

      <section class="space-y-3" aria-labelledby="gaps-heading">
        <h2 id="gaps-heading" class="text-lg font-semibold">Gaps</h2>
        {#if gaps.length === 0}
          <p class="text-sm text-muted-foreground">There are no gaps in this period.</p>
        {:else}
          <Table.Root>
            <Table.Header>
              <Table.Row>
                <Table.Head>Start</Table.Head>
                <Table.Head>End</Table.Head>
                <Table.Head class="text-right">Duration</Table.Head>
                <Table.Head>Filled</Table.Head>
              </Table.Row>
            </Table.Header>
            <Table.Body>
              {#each rows as gap, i (i)}
                <Table.Row>
                  <Table.Cell class="font-medium">
                    {at(gap.startMills)}
                  </Table.Cell>
                  <Table.Cell>
                    {#if gap.ongoing}Now{:else}{at(gap.endMills)}{/if}
                  </Table.Cell>
                  <Table.Cell class="text-right tabular-nums">
                    {formatMinutesDuration(gap.durationMinutes ?? 0)}
                  </Table.Cell>
                  <Table.Cell>
                    {#if gap.filledAtMills == null}
                      <span class="text-muted-foreground">Not filled</span>
                    {:else}
                      {at(gap.filledAtMills)}
                    {/if}
                  </Table.Cell>
                </Table.Row>
              {/each}
            </Table.Body>
          </Table.Root>
          {#if rows.length < gaps.length}
            <Button variant="outline" size="sm" onclick={() => (shown += PAGE_SIZE)}>
              Show more gaps
            </Button>
          {/if}
        {/if}
      </section>
    {/if}
  </div>
{/if}
