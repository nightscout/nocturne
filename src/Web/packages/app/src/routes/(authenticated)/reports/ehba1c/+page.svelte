<script lang="ts">
  import { page } from "$app/state";
  import type { SensorRangeShare } from "#lib/api/index.js";
  import { estimated } from "#lib/utils/shown-glucose.svelte.js";
  import SensorRangeNote from "#lib/components/reports/SensorRangeNote.svelte";
  import { onMount, tick } from "svelte";
  import { MediaQuery, SvelteMap } from "svelte/reactivity";
  import { Tooltip } from "layerchart";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Activity from "@lucide/svelte/icons/activity";
  import Plus from "@lucide/svelte/icons/plus";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import * as Card from "#lib/components/ui/card/index.js";
  import {
    EmptyState,
    NotAvailable,
    ReadFailed,
    ReadPending,
  } from "#lib/components/shared/index.js";
  import { labResultArtwork } from "#lib/watercolour-icons.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import { ConfirmDialog } from "#lib/components/ui/confirm-dialog/index.js";
  import {
    getAvailableYears,
    getEHbA1cTimeline,
  } from "#lib/api/generated/dataOverviews.generated.remote.js";
  import * as labResultsApi from "#lib/api/generated/labHbA1cs.generated.remote.js";
  import type {
    DataOverviewYearsResponse,
    EHbA1cPoint,
    EHbA1cTimelineResponse,
    LabHbA1cResult,
    A1cDisplayValue,
    A1cDisplayReferences,
    TimeZoneUnavailableReason,
  } from "@nocturne/api-client";
  import { a1cUnits } from "#lib/stores/appearance-store.svelte.js";
  import {
    a1cLabel,
    a1cDisplayValue,
    formatA1c,
    formatA1cZone,
  } from "#lib/utils/a1c-formatting.js";
  import { bgLabel, formatLongDate, bgText } from "#lib/utils/formatting.js";
  import { startOfDay, toDayString } from "#lib/utils/date-range.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import {
    setReportPrintMeta,
    setReportPrintPreparation,
  } from "#lib/components/reports/print/report-print.svelte.js";
  import EHbA1cTimelineChart from "#lib/components/reports/ehba1c/EHbA1cTimelineChart.svelte";
  import ExcludedTimeNotice from "#lib/components/reports/ExcludedTimeNotice.svelte";
  import { reportToday, reportYear } from "#lib/reports/report-day.js";
  import TimeZoneNote from "#lib/components/reports/TimeZoneNote.svelte";
  import { fresh } from "#lib/api/fresh-query.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";

  const sent = documentAnswers();

  type ChartPoint = {
    date: Date;
    estimatedA1cPercent: number;
    a1cDisplay?: A1cDisplayValue;
    weightedAverageGlucoseMgdl: number;
    outsideSensorRange?: SensorRangeShare;
    readingCount: number;
    daysWithData: number;
  };

  // Display bounds come from the same backend conversion as the plotted values.
  const A1C_ZONES: { key: string; label: string; swatch: string }[] = [
    { key: "healthy", label: "Non-diabetic range", swatch: "var(--ehba1c-zone-healthy)" },
    { key: "target", label: "Type 1 diabetes target", swatch: "var(--ehba1c-zone-target)" },
    { key: "high", label: "Elevated", swatch: "var(--ehba1c-zone-high)" },
    { key: "veryHigh", label: "Very high", swatch: "var(--ehba1c-zone-very-high)" },
  ];

  const ZOOM_PRESETS: { key: string; label: string; months: number | null }[] = [
    {
      key: "3m",
      // @wc-include
      label: "3 months",
      months: 3,
    },
    {
      key: "6m",
      // @wc-include
      label: "6 months",
      months: 6,
    },
    {
      key: "1y",
      // @wc-include
      label: "1 year",
      months: 12,
    },
    { key: "all", label: "All", months: null },
  ];

  const HALF_DAY_MS = 12 * 60 * 60 * 1000;

  /** Months up to the last day, or the dates dragged on the strip; null is all. */
  let picked = $state.raw<number | [Date, Date] | null>(null);

  let loading = $state(true);
  let error = $state<unknown>(null);
  let timelines = $state.raw<EHbA1cTimelineResponse[]>([]);
  const points = $derived(timelines.flatMap((timeline): EHbA1cPoint[] => timeline.points ?? []));
  let references = $state<A1cDisplayReferences>();
  let timeZoneReason = $state<TimeZoneUnavailableReason>();

  /** Undefined until the list is read. */
  let readLabs = $state<LabHbA1cResult[]>();
  let labReadFailed = $state(false);
  const labResults = $derived(readLabs ?? []);
  let newLabDate = $state("");
  let newLabValue = $state("");
  let newLabNote = $state("");

  // A draft entered in the previous unit must not be submitted in the new unit.
  $effect(() => {
    void a1cUnits.current;
    newLabValue = "";
  });
  let savingLabResult = $state(false);
  let labResultError = $state<string | null>(null);
  let pendingDeleteLabResult = $state<LabHbA1cResult | null>(null);

  /** Local midnight of a lab result's calendar day, where the estimate points sit. */
  function labDay(measuredAt: string | undefined): Date {
    return startOfDay(measuredAt ?? "");
  }

  function dateKey(date: Date): string {
    return `${date.getFullYear()}-${date.getMonth()}-${date.getDate()}`;
  }

  function toChartPoints(points: EHbA1cPoint[]): ChartPoint[] {
    const all: ChartPoint[] = [];
    for (const point of points) {
      const [y, m, d] = (point.date ?? "").split("-").map(Number);
      if (!y || !m || !d) continue;
      all.push({
        date: new Date(y, m - 1, d),
        estimatedA1cPercent: point.estimatedA1cPercent ?? 0,
        a1cDisplay: point.a1cDisplay,
        weightedAverageGlucoseMgdl: point.weightedAverageGlucoseMgdl ?? 0,
        outsideSensorRange: point.outsideSensorRange,
        readingCount: point.readingCount ?? 0,
        daysWithData: point.daysWithData ?? 0,
      });
    }
    return all.sort((a, b) => a.date.getTime() - b.date.getTime());
  }

  const chartData = $derived(toChartPoints(points));

  /** The first and last day with an estimate or a lab result. */
  const timelineBounds = $derived.by(() => {
    const dates = [...chartData, ...labChartPoints].map((point) => point.date.getTime());
    return dates.length > 0
      ? { first: new Date(Math.min(...dates)), last: new Date(Math.max(...dates)) }
      : null;
  });

  /** The dates shown, null for all: worked out again when a lab result moves the first or last day. */
  const zoom = $derived(
    picked === null
      ? null
      : typeof picked === "number"
        ? presetZoom(picked)
        : withinTimeline(picked)
  );

  function presetZoom(months: number | null): [Date, Date] | null {
    if (months === null || !timelineBounds) return null;
    const { last } = timelineBounds;
    const lastDay = new Date(last.getFullYear(), last.getMonth() - months + 1, 0).getDate();
    const from = new Date(
      last.getFullYear(),
      last.getMonth() - months,
      Math.min(last.getDate(), lastDay)
    );
    return withinTimeline([from, new Date(last.getTime() + HALF_DAY_MS)]);
  }

  function withinTimeline([from, to]: [Date, Date]): [Date, Date] | null {
    if (!timelineBounds) return null;
    const { first, last } = timelineBounds;
    if (from > last || to < first || (from <= first && to >= last)) return null;
    return [
      from < first ? first : from,
      new Date(Math.min(to.getTime(), last.getTime() + HALF_DAY_MS)),
    ];
  }

  setReportPrintMeta(() => {
    if (!timelineBounds) return {};
    const [from, to] = zoom ?? [timelineBounds.first, timelineBounds.last];
    return { period: { from: toDayString(from), to: toDayString(to) } };
  });
  const latest = $derived(chartData.length > 0 ? chartData[chartData.length - 1] : undefined);

  function isShown(date: Date): boolean {
    return !zoom || (date >= zoom[0] && date <= zoom[1]);
  }

  /** Of the period the chart shows. */
  const extremes = $derived.by(() => {
    const shown = chartData.filter((point) => isShown(point.date));
    if (shown.length === 0) return undefined;
    let highest = shown[0];
    let lowest = shown[0];
    for (const p of shown) {
      if (p.estimatedA1cPercent > highest.estimatedA1cPercent) highest = p;
      if (p.estimatedA1cPercent < lowest.estimatedA1cPercent) lowest = p;
    }
    return { highest, lowest };
  });

  const zoneBands = $derived(
    A1C_ZONES.map((zone, i) => {
      return {
        ...zone,
        isLast: i === A1C_ZONES.length - 1,
        yMin:
          a1cDisplayValue(
            i === 0
              ? references?.minimum
              : [references?.healthy, references?.target, references?.elevated][i - 1]
          ) ?? 0,
        yMax:
          a1cDisplayValue(
            [references?.healthy, references?.target, references?.elevated, references?.veryHigh][i]
          ) ?? 0,
      };
    })
  );

  const formatZoneRange = (band: (typeof zoneBands)[number]) =>
    formatA1cZone(band.yMin, band.yMax, band.isLast);

  /** Room below and above every estimate and lab result, so a lab marker stays inside the plot. */
  const yDomain = $derived.by((): [number, number] => {
    const values = [...chartData, ...labChartPoints].map((p) => a1cDisplayValue(p.a1cDisplay) ?? 0);
    const dataMax =
      values.length > 0 ? Math.max(...values) : (a1cDisplayValue(references?.target) ?? 0);
    const padding = a1cUnits.current === "percent" ? 0.5 : (references?.mmolMolPadding ?? 0);
    return [
      Math.min(
        a1cDisplayValue(references?.minimum) ?? 0,
        ...values.map((value) => value - padding)
      ),
      Math.max(dataMax + padding, a1cDisplayValue(references?.target) ?? 0),
    ];
  });

  /** The zone boundaries the dashed rules mark, low to high, with the zone on each side. */
  const boundaries = $derived(
    zoneBands.slice(0, -1).map((band, i) => ({
      key: band.key,
      value: band.yMax,
      below: `${band.label} ${formatZoneRange(band)}`,
      above: `${zoneBands[i + 1].label} ${formatZoneRange(zoneBands[i + 1])}`,
    }))
  );

  function isPresetActive(months: number | null): boolean {
    const preset = presetZoom(months);
    if (zoom === null) return months === null;
    if (preset === null) return false;
    return preset[0].getTime() === zoom[0].getTime() && preset[1].getTime() === zoom[1].getTime();
  }

  async function readYears(): Promise<DataOverviewYearsResponse> {
    const years = await sent.take<DataOverviewYearsResponse>("getAvailableYears");
    return years ?? fresh(getAvailableYears());
  }

  let labResultsReread = false;

  async function readLabResults() {
    try {
      const results =
        (await sent.take<LabHbA1cResult[]>("getLabResults")) ??
        (await fresh(labResultsApi.getAll()));
      // The form works while the page loads, and this list can be older than what it saved.
      if (!labResultsReread) readLabs = results ?? [];
    } catch (err) {
      labReadFailed = true;
      console.error("Failed to load lab results:", err);
    }
  }

  async function rereadLabResults() {
    const results = await fresh(labResultsApi.getAll());
    labResultsReread = true;
    readLabs = results ?? [];
  }

  function readTimelines(years: number[] | undefined): Promise<EHbA1cTimelineResponse[]> {
    return Promise.all(
      (years?.length ? years : [Number(reportToday().slice(0, 4))]).map((year) =>
        fresh(getEHbA1cTimeline({ year }))
      )
    );
  }

  let excludedTime = $state<ExcludedTimeNotice>();
  let settled!: () => void;
  const loaded = new Promise<void>((resolve) => (settled = resolve));
  // The note reads the years only once the page has read which years there are.
  setReportPrintPreparation(async () => {
    await loaded;
    await tick();
    await excludedTime?.settle();
  });

  async function loadAll() {
    loading = true;
    error = null;
    try {
      const [{ years, timeZoneUnavailableReason }, sentTimelines] = await Promise.all([
        readYears(),
        sent.take<EHbA1cTimelineResponse[]>("getEHbA1cTimelines"),
        readLabResults(),
      ]);
      timelines = sentTimelines ?? (await readTimelines(years));
      references = timelines[0]?.a1cReferences;
      timeZoneReason =
        timeZoneUnavailableReason ??
        timelines.find((timeline) => timeline.timeZoneUnavailableReason)?.timeZoneUnavailableReason;
    } catch (err) {
      error = err;
      console.error("Failed to load eHbA1c timeline:", err);
    } finally {
      loading = false;
      settled();
    }
  }

  /**
   * Lab draws are shown as standalone markers — never connected by a line and never fed back into
   * the eHbA1c calculation, which only ever reads SensorGlucose/MeterGlucose.
   */
  const labChartPoints = $derived(
    labResults.map((r) => ({
      id: r.id,
      date: labDay(r.measuredAt),
      valuePercent: r.valuePercent ?? 0,
      a1cDisplay: r.a1cDisplay,
      displayValue: a1cDisplayValue(r.a1cDisplay) ?? 0,
      note: r.note,
    }))
  );

  /**
   * CSS pixels around a lab marker, across and up or down, within which the tooltip shows that lab
   * draw. Kept tight so the days around a lab draw, and the date axis below it, stay readable.
   */
  const LAB_SNAP_PX = { fine: 12, coarse: 16 };
  const coarsePointer = new MediaQuery("pointer: coarse");

  /**
   * A lab draw is one day wide on a year of daily estimates, so the tooltip snaps to the nearest
   * lab marker when the pointer is within {@link LAB_SNAP_PX} of it, and shows lab results only
   * then. `pointerX` and `pointerY` are in the plot coordinates of the scales.
   */
  function snapToLab(
    hovered: Date,
    pointerX: number,
    pointerY: number,
    xScale: (value: Date) => number,
    yScale: (value: number) => number
  ): { date: Date; labs: typeof labChartPoints } {
    const reach = coarsePointer.current ? LAB_SNAP_PX.coarse : LAB_SNAP_PX.fine;
    let nearest: Date | null = null;
    let nearestDistance = reach;
    for (const labPoint of labChartPoints) {
      if (!isShown(labPoint.date)) continue;
      if (Math.abs(yScale(labPoint.displayValue) - pointerY) > reach) continue;
      const distance = Math.abs(xScale(labPoint.date) - pointerX);
      if (distance <= nearestDistance) {
        nearest = labPoint.date;
        nearestDistance = distance;
      }
    }
    if (!nearest) return { date: hovered, labs: [] };
    const key = dateKey(nearest);
    return {
      date: nearest,
      labs: labChartPoints.filter((point) => dateKey(point.date) === key && isShown(point.date)),
    };
  }

  function displayValueForChartDate(date: Date): number | null {
    if (chartData.length === 0) return null;
    const timestamp = date.getTime();
    if (
      timestamp < chartData[0].date.getTime() ||
      timestamp > chartData[chartData.length - 1].date.getTime()
    ) {
      return null;
    }
    const nextIndex = chartData.findIndex((point) => point.date.getTime() >= timestamp);
    if (nextIndex === 0) return a1cDisplayValue(chartData[0].a1cDisplay) ?? null;
    if (nextIndex === -1)
      return a1cDisplayValue(chartData[chartData.length - 1].a1cDisplay) ?? null;

    const previous = chartData[nextIndex - 1];
    const next = chartData[nextIndex];
    const progress =
      (timestamp - previous.date.getTime()) / (next.date.getTime() - previous.date.getTime());
    const previousValue = a1cDisplayValue(previous.a1cDisplay) ?? 0;
    const nextValue = a1cDisplayValue(next.a1cDisplay) ?? 0;
    return previousValue + (nextValue - previousValue) * progress;
  }

  const displayChartData = $derived.by(() => {
    const rows = new SvelteMap<number, { date: Date; displayValue: number }>();
    for (const point of chartData) {
      rows.set(point.date.getTime(), {
        date: point.date,
        displayValue: a1cDisplayValue(point.a1cDisplay) ?? 0,
      });
    }
    // A lab-only date gets a synthetic row with the interpolated estimate solely to give the tooltip
    // a hover target there. `extremes` reads `chartData`, so the summaries never see these rows.
    for (const labPoint of labChartPoints) {
      if (!rows.has(labPoint.date.getTime())) {
        const displayValue = displayValueForChartDate(labPoint.date);
        if (displayValue !== null) {
          rows.set(labPoint.date.getTime(), { date: labPoint.date, displayValue });
        }
      }
    }
    return [...rows.values()].sort((a, b) => a.date.getTime() - b.date.getTime());
  });

  async function addLabResult() {
    const value = Number(newLabValue);
    if (!newLabDate || !newLabValue || Number.isNaN(value)) return;
    savingLabResult = true;
    labResultError = null;
    try {
      await labResultsApi.create({
        measuredAt: newLabDate,
        value,
        unit: a1cUnits.current,
        note: newLabNote || undefined,
      });
      await rereadLabResults();
      newLabDate = "";
      newLabValue = "";
      newLabNote = "";
    } catch (err) {
      labResultError = describeSubmitError(err, "Failed to save lab result");
    } finally {
      savingLabResult = false;
    }
  }

  async function confirmDeleteLabResult() {
    const target = pendingDeleteLabResult;
    pendingDeleteLabResult = null;
    if (!target?.id) return;
    try {
      await labResultsApi.remove(target.id);
      await rereadLabResults();
    } catch (err) {
      labResultError = describeSubmitError(err, "Failed to delete lab result");
    }
  }

  onMount(() => {
    queueMicrotask(loadAll);
  });
</script>

<div class="@container space-y-6">
  <ExcludedTimeNotice
    bind:this={excludedTime}
    periods={timelines.flatMap(({ year }) => (year === undefined ? [] : [reportYear(year)]))}
  />
  <Card.Root>
    <Card.Header class="flex flex-row flex-wrap items-start justify-between gap-4">
      <div>
        <Card.Title class="flex items-center gap-2">
          <Activity class="h-5 w-5 text-muted-foreground" />
          Estimated {a1cLabel()} ({a1cLabel(true)})
        </Card.Title>
        <Card.Description>
          {a1cLabel(true)} estimates what a lab {a1cLabel()} test would read on a given day. For
          each day, it takes the average glucose from every reading in the trailing 90 days and
          weights each day's contribution by recency. The most recent ~30 days count for roughly
          half the estimate. The weight tapers off exponentially for older days. This is similar to
          how glycated hemoglobin reflects glucose exposure over a red blood cell's ~90–120 day
          lifespan. That weighted average glucose is then converted to NGSP percent with the ADAG
          formula: {a1cLabel(true)} (%) = (average glucose in mg/dL + 46.7) / 28.7.
        </Card.Description>
      </div>
      <p class="hidden shrink-0 text-sm text-muted-foreground print:block">
        {a1cUnits.current === "percent" ? "Shown in % (NGSP)" : "Shown in mmol/mol (IFCC)"}
      </p>
    </Card.Header>
    <Card.Content>
      {#if loading}
        <div class="flex h-[320px] items-center justify-center text-muted-foreground">
          <Loader2 class="h-5 w-5 animate-spin mr-2" /> Loading {a1cLabel(true)} timeline...
        </div>
      {:else if error}
        <div class="flex h-[320px] items-center justify-center text-destructive">
          Failed to load {a1cLabel(true)} data. Try again later.
        </div>
      {:else if chartData.length === 0 && timeZoneReason}
        <p class="text-sm text-muted-foreground">
          <TimeZoneNote reason={timeZoneReason}>
            This report cannot group readings into local days to estimate HbA1c.
          </TimeZoneNote>
        </p>
      {:else if chartData.length === 0}
        <div class="flex h-[320px] items-center justify-center">
          <EmptyState
            art="report-pages"
            size="compact"
            title="Not enough glucose history yet"
            body="Each point needs at least a month of readings within the trailing 90 days."
          />
        </div>
      {:else}
        {#if latest}
          <div class="mb-4 flex flex-wrap items-baseline gap-x-6 gap-y-1">
            <div>
              <span class="text-3xl font-semibold tabular-nums">
                {estimated(formatA1c(latest.a1cDisplay), !!latest.outsideSensorRange)}
              </span>
              <span class="ml-2 text-sm text-muted-foreground">
                latest estimate ({formatLongDate(latest.date)})
              </span>
            </div>
            <div class="text-sm text-muted-foreground">
              Weighted mean glucose:
              {estimated(bgText(latest.weightedAverageGlucoseMgdl), !!latest.outsideSensorRange)}
              {bgLabel()}
            </div>
            {#if extremes}
              <div class="text-sm text-muted-foreground">
                Highest:
                <span class="font-medium text-foreground">
                  {estimated(
                    formatA1c(extremes.highest.a1cDisplay),
                    !!extremes.highest.outsideSensorRange
                  )}
                </span>
                ({formatLongDate(extremes.highest.date)})
              </div>
              <div class="text-sm text-muted-foreground">
                Lowest:
                <span class="font-medium text-foreground">
                  {estimated(
                    formatA1c(extremes.lowest.a1cDisplay),
                    !!extremes.lowest.outsideSensorRange
                  )}
                </span>
                ({formatLongDate(extremes.lowest.date)})
              </div>
            {/if}
          </div>
          <SensorRangeNote share={latest.outsideSensorRange} ofReadings />
        {/if}

        <div
          class="mb-3 flex flex-wrap items-center justify-end gap-1 print:hidden"
          role="group"
          aria-label="Period"
        >
          {#each ZOOM_PRESETS as preset (preset.key)}
            <Button
              size="sm"
              variant={isPresetActive(preset.months) ? "secondary" : "ghost"}
              aria-pressed={isPresetActive(preset.months)}
              onclick={() => (picked = presetZoom(preset.months) && preset.months)}
            >
              {preset.label}
            </Button>
          {/each}
        </div>

        <EHbA1cTimelineChart
          data={displayChartData}
          labPoints={labChartPoints.map((point) => ({
            id: point.id,
            date: point.date,
            displayValue: point.displayValue,
            title: `Lab result: ${formatA1c(point.a1cDisplay)} (${formatLongDate(point.date)})${point.note ? ` — ${point.note}` : ""}`,
          }))}
          {boundaries}
          zones={zoneBands.map((band) => ({ key: band.key, color: band.swatch }))}
          {yDomain}
          {zoom}
          onZoom={(domain) => (picked = domain)}
        >
          {#snippet tooltip(context)}
            <Tooltip.Root
              {context}
              class="bg-popover text-popover-foreground rounded-md border p-3 shadow-lg [&:not(:has([data-tooltip-rows]))]:hidden"
            >
              {#snippet children({ data })}
                {@const snapped = snapToLab(
                  context.x(data),
                  context.tooltip.x - context.padding.left,
                  context.tooltip.y - context.padding.top,
                  context.xScale,
                  context.yScale
                )}
                {@const hoveredDate = snapped.date}
                {@const hoveredDateKey = dateKey(hoveredDate)}
                {@const eHbA1cPoint = chartData.find(
                  (point) => dateKey(point.date) === hoveredDateKey
                )}
                {@const labResultsForDate = snapped.labs}
                {#if eHbA1cPoint || labResultsForDate.length > 0}
                  <div class="mb-2 text-sm font-semibold">{formatLongDate(hoveredDate)}</div>
                  <div
                    class="min-w-56 space-y-1.5 text-sm"
                    data-tooltip-rows
                    data-testid="ehba1c-tooltip"
                  >
                    {#if eHbA1cPoint}
                      <div class="grid grid-cols-[1fr_auto] items-center gap-x-4">
                        <span class="flex min-w-0 items-center gap-2 text-muted-foreground">
                          <span
                            class="h-2 w-2 shrink-0 rounded-full bg-foreground color-key"
                          ></span>
                          <span>{a1cLabel(true)}</span>
                        </span>
                        <span class="font-mono font-medium tabular-nums">
                          {estimated(
                            formatA1c(eHbA1cPoint.a1cDisplay),
                            !!eHbA1cPoint.outsideSensorRange
                          )}
                        </span>
                      </div>
                    {/if}
                    {#each labResultsForDate as labResult (labResult.id)}
                      <div class="grid grid-cols-[1fr_auto] items-center gap-x-4">
                        <span class="flex min-w-0 items-center gap-2 text-muted-foreground">
                          <span
                            class="h-0 w-0 shrink-0 border-x-4 border-b-8 border-x-transparent border-b-foreground color-key"
                          ></span>
                          <span>Lab result</span>
                        </span>
                        <span class="font-mono font-medium tabular-nums">
                          {formatA1c(labResult.a1cDisplay)}
                        </span>
                        {#if labResult.note}
                          <span class="col-span-2 truncate text-xs text-muted-foreground">
                            {labResult.note}
                          </span>
                        {/if}
                      </div>
                    {/each}
                  </div>
                {/if}
              {/snippet}
            </Tooltip.Root>
          {/snippet}
        </EHbA1cTimelineChart>

        <div class="mt-4 flex flex-wrap items-center justify-center gap-x-5 gap-y-2 text-sm">
          {#each zoneBands as band (band.key)}
            <div class="flex items-center gap-1.5" data-testid="ehba1c-zone-key">
              <span
                class="inline-block h-1 w-5 rounded-full bg-(--zone-color) color-key"
                style:--zone-color={band.swatch}
              ></span>
              <span>{band.label} ({formatZoneRange(band)})</span>
            </div>
          {/each}
          <div class="flex items-center gap-1.5">
            <svg width="20" height="4" aria-hidden="true" class="text-muted-foreground">
              <line
                x1="0"
                y1="2"
                x2="20"
                y2="2"
                stroke="currentColor"
                stroke-width="1.5"
                stroke-dasharray="4 3"
              />
            </svg>
            <span>Boundary: the lower limit of the range in its color</span>
          </div>
          {#if labChartPoints.length > 0}
            <div class="flex items-center gap-1.5">
              <span
                class="inline-block h-0 w-0 border-x-4 border-b-7 border-x-transparent border-b-foreground color-key"
              ></span>
              <span>Lab result (not included in the calculation)</span>
            </div>
          {/if}
        </div>
      {/if}
    </Card.Content>
  </Card.Root>

  <!-- No share reads the lab results, so an empty list would say that there are none. -->
  {#if page.data.isShareHost}
    <NotAvailable parts={["Lab results"]} />
  {:else}
    <Card.Root class={readLabs?.length || labReadFailed ? undefined : "print:hidden"}>
      <Card.Header>
        <Card.Title>Lab results</Card.Title>
        <p class="hidden text-sm text-muted-foreground print:block">
          Lab {a1cLabel()} draws, shown as triangles on the chart above. They are not included in
          the {a1cLabel(true)} calculation.
        </p>
        <Card.Description class="print:hidden">
          Enter a lab {a1cLabel()} result here. It shows as a triangle marker on the chart above, so
          you can see how closely the {a1cLabel(true)} estimate tracks an actual lab draw. Lab
          results are not included in the {a1cLabel(true)} calculation itself. The date below is the
          date the blood was drawn, not the date you enter it here.
        </Card.Description>
      </Card.Header>
      <Card.Content class="space-y-4">
        {#if readLabs === undefined && labReadFailed}
          <ReadFailed
            compact
            message="Could not load the lab results. Reload the page to try again."
          />
        {:else if readLabs === undefined}
          <ReadPending />
        {:else if labResults.length === 0}
          <EmptyState art={labResultArtwork} size="compact" title="No lab results added yet" />
        {:else}
          <ul class="divide-border divide-y">
            {#each
              [...labResults].sort((a, b) =>
                (b.measuredAt ?? "").localeCompare(a.measuredAt ?? "")
              ) as result (result.id)
            }
              <li class="flex items-center justify-between gap-3 py-2">
                <div>
                  <div class="text-sm font-medium">
                    {formatA1c(result.a1cDisplay)}
                    {#if result.note}
                      <span class="text-muted-foreground font-normal">— {result.note}</span>
                    {/if}
                  </div>
                  <div class="text-xs text-muted-foreground">
                    {formatLongDate(labDay(result.measuredAt))}
                  </div>
                </div>
                <Button
                  variant="ghost"
                  size="icon"
                  class="print:hidden"
                  aria-label="Delete lab result"
                  onclick={() => (pendingDeleteLabResult = result)}
                >
                  <Trash2 class="size-4" />
                </Button>
              </li>
            {/each}
          </ul>
        {/if}

        <div class="grid gap-3 @xl:grid-cols-3 print:hidden">
          <div class="space-y-1.5">
            <Label for="lab-date">Date of blood draw</Label>
            <Input id="lab-date" type="date" bind:value={newLabDate} />
          </div>
          <div class="space-y-1.5">
            <Label for="lab-value">
              Result ({a1cUnits.current === "percent" ? "%" : "mmol/mol"})
            </Label>
            <Input
              id="lab-value"
              type="number"
              step={a1cUnits.current === "percent" ? "0.01" : "0.1"}
              bind:value={newLabValue}
              placeholder={
                a1cUnits.current === "percent" ? "For example, 6.54" : "For example, 50.3"
              }
            />
          </div>
          <div class="space-y-1.5">
            <Label for="lab-note">Note (optional)</Label>
            <Input
              id="lab-note"
              type="text"
              maxlength={500}
              bind:value={newLabNote}
              placeholder="For example, GP lab"
            />
          </div>
        </div>

        {#if labResultError}
          <p class="text-destructive text-sm print:hidden">{labResultError}</p>
        {/if}

        <Button
          class="print:hidden"
          onclick={addLabResult}
          disabled={savingLabResult || !newLabDate || !newLabValue}
        >
          {#if savingLabResult}
            <Loader2 class="size-4 animate-spin" />
          {:else}
            <Plus class="size-4" />
          {/if}
          Add lab result
        </Button>
      </Card.Content>
    </Card.Root>
  {/if}
</div>

<ConfirmDialog
  open={pendingDeleteLabResult !== null}
  onOpenChange={(o) => {
    if (!o) pendingDeleteLabResult = null;
  }}
  title="Delete this lab result?"
  confirmLabel="Delete"
  onConfirm={confirmDeleteLabResult}
>
  {#snippet description()}
    {#if pendingDeleteLabResult}
      Delete the {formatA1c(pendingDeleteLabResult.a1cDisplay)} lab result from
      {formatLongDate(labDay(pendingDeleteLabResult.measuredAt))}.
    {/if}
  {/snippet}
</ConfirmDialog>
