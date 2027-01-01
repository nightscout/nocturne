<script lang="ts">
  import { timeDay } from "d3-time";
  import { withAll } from "#lib/utils/collections.js";
  import { page } from "$app/state";
  import { satisfiesScope } from "#lib/authorization/scopes.js";
  import { toast } from "svelte-sonner";
  import { permissionGatedMutationError } from "#lib/forms/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Input } from "#lib/components/ui/input/index.js";
  import { Card, CardContent, CardHeader, CardTitle } from "#lib/components/ui/card/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import * as Table from "#lib/components/ui/table/index.js";
  import { setReportPrintMeta } from "#lib/components/reports/print/report-print.svelte.js";
  import { startOfDay, toDayString } from "#lib/utils/date-range.js";
  import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
  } from "#lib/components/ui/select/index.js";
  import {
    getSuggestions as getCompressionLowSuggestions,
    getSuggestion as getCompressionLowSuggestion,
    reviewSuggestions as reviewCompressionLows,
    triggerDetection as triggerCompressionLowDetection,
  } from "#lib/api/generated/compressionLows.generated.remote.js";
  import { documentAnswers } from "#lib/reports/document-answers.svelte.js";
  import { setRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import TimeZoneLine from "#lib/components/shared/TimeZoneLine.svelte";
  import { contextResource } from "#lib/hooks/resource-context.svelte.js";
  import ReportGlucoseChart from "#lib/components/reports/ReportGlucoseChart.svelte";
  import SelectedRange from "#lib/components/reports/SelectedRange.svelte";
  import CompressionLowRunResult from "#lib/components/reports/CompressionLowRunResult.svelte";
  import Check from "@lucide/svelte/icons/check";
  import X from "@lucide/svelte/icons/x";
  import Clock from "@lucide/svelte/icons/clock";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import RefreshCw from "@lucide/svelte/icons/refresh-cw";
  import ArrowLeft from "@lucide/svelte/icons/arrow-left";
  import { EmptyState, NotAvailable } from "#lib/components/shared/index.js";
  import { bgLabel, formatShortDate, time, bgText } from "#lib/utils/formatting.js";
  import {
    CompressionLowBatchAction,
    CompressionLowConfidenceBand,
    CompressionLowStatus,
    type CompressionLowSuggestion,
    type DetectionResult,
  } from "#lib/api/index.js";
  import { fresh } from "#lib/api/fresh-query.js";
  import { estimated, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";

  setRecordZone(reportTimeZone);

  // Accepting, dismissing, deleting and re-running detection all write state
  // spans and suggestion rows, so the server gates them on glucose.readwrite.
  const canReviewSuggestions = $derived(
    satisfiesScope(page.data.effectivePermissions ?? [], "glucose.readwrite")
  );
  const NEEDS_GLUCOSE_READWRITE =
    "Reviewing compression lows requires the glucose.readwrite permission.";

  const mutationError = (err: unknown) =>
    permissionGatedMutationError(err, NEEDS_GLUCOSE_READWRITE);

  const suggestionsQuery = $derived(getCompressionLowSuggestions({}));
  const readSuggestions = documentAnswers().over(
    "getCompressionLowSuggestions",
    getCompressionLowSuggestions
  );
  const suggestionsResource = contextResource(() => readSuggestions({}), {
    errorTitle: "Error loading compression low history",
  });

  const suggestions = $derived(suggestionsResource.current ?? []);

  /**
   * Local midnight of a night's calendar date. `nightOf` is a date sent as UTC midnight, which
   * local getters would read as the previous day west of UTC.
   */
  function nightDate(nightOf: string | Date): Date {
    const utc = nightOf instanceof Date ? nightOf : new Date(nightOf);
    return startOfDay(utc.toISOString().slice(0, 10));
  }

  // Spans the nights the printed table lists, so the header matches the rows.
  const nightSpan = $derived.by(() => {
    const nights = filteredSuggestions.flatMap((s) =>
      s.nightOf ? [nightDate(s.nightOf).getTime()] : []
    );
    if (nights.length === 0) return null;
    return {
      from: toDayString(Math.min(...nights)),
      to: toDayString(timeDay.offset(new Date(Math.max(...nights)), 1)),
    };
  });

  setReportPrintMeta(() => ({
    period: nightSpan ?? { label: "All recorded nights" },
  }));

  let statusFilter = $state<string>("all");
  let selectedSuggestions = $state<Set<string>>(new Set());
  let activeSuggestion = $state<string | null>(null);
  let lastClickedIndex = $state<number>(-1);
  let suggestionDetail = $state<Awaited<ReturnType<typeof getCompressionLowSuggestion>> | null>(
    null
  );
  let brushDomain = $state<[Date, Date] | null>(null);
  let isLoading = $state(false);
  let testStartDate = $state("");
  let testEndDate = $state("");
  let detectionResult = $state<DetectionResult | null>(null);

  const filteredSuggestions = $derived.by(() => {
    if (statusFilter === "all") return suggestions;
    return suggestions.filter(
      (s: CompressionLowSuggestion) => s.status?.toLowerCase() === statusFilter.toLowerCase()
    );
  });

  const pendingCount = $derived(
    suggestions.filter((s: CompressionLowSuggestion) => s.status?.toLowerCase() === "pending")
      .length
  );

  const selectionCount = $derived(selectedSuggestions.size);
  const isBulkMode = $derived(selectionCount > 1);

  // Auto-select first suggestion when list loads or filter changes
  $effect(() => {
    if (filteredSuggestions.length > 0 && !activeSuggestion) {
      const first = filteredSuggestions[0];
      if (first?.id) {
        // Deferred so this effect does not track what the load reads.
        const id = first.id;
        queueMicrotask(() => loadSuggestionDetail(id));
      }
    }
  });

  function handleItemClick(suggestion: CompressionLowSuggestion, index: number, event: MouseEvent) {
    if (!suggestion.id) return;

    if (event.shiftKey && lastClickedIndex >= 0) {
      const start = Math.min(lastClickedIndex, index);
      const end = Math.max(lastClickedIndex, index);
      selectedSuggestions = withAll(
        selectedSuggestions,
        filteredSuggestions.slice(start, end + 1).flatMap((s) => (s.id ? [s.id] : []))
      );
    } else {
      selectedSuggestions = new Set([suggestion.id]);
    }

    lastClickedIndex = index;
    loadSuggestionDetail(suggestion.id);
  }

  async function loadSuggestionDetail(id: string) {
    activeSuggestion = id;
    if (selectedSuggestions.size === 0) {
      selectedSuggestions = new Set([id]);
    }
    suggestionDetail = await fresh(getCompressionLowSuggestion(id));
    if (
      suggestionDetail &&
      suggestionDetail.suggestion?.startMills &&
      suggestionDetail.suggestion?.endMills
    ) {
      brushDomain = [
        new Date(suggestionDetail.suggestion.startMills),
        new Date(suggestionDetail.suggestion.endMills),
      ];
    }
  }

  async function review(action: CompressionLowBatchAction) {
    if (selectedSuggestions.size === 0) return;
    isLoading = true;
    const ids = [...selectedSuggestions];
    const reviewed = new Set(ids);
    const firstSelectedIndex = filteredSuggestions.findIndex((s) => s.id === ids[0]);
    const reviewedStatus =
      action === CompressionLowBatchAction.Accept
        ? CompressionLowStatus.Accepted
        : CompressionLowStatus.Dismissed;
    const optimistic = (current: CompressionLowSuggestion[]) =>
      action === CompressionLowBatchAction.Delete
        ? current.filter((s) => !s.id || !reviewed.has(s.id))
        : current.map((s) => (s.id && reviewed.has(s.id) ? { ...s, status: reviewedStatus } : s));
    try {
      const call = reviewCompressionLows({
        action,
        items: ids.map((id) =>
          action === CompressionLowBatchAction.Accept && id === activeSuggestion && brushDomain
            ? { id, startMills: brushDomain[0].getTime(), endMills: brushDomain[1].getTime() }
            : { id }
        ),
      }).updates(suggestionsQuery.withOverride(optimistic));
      selectedSuggestions = new Set();
      selectNextSuggestion(firstSelectedIndex);
      await call;
    } catch (err) {
      toast.error(mutationError(err));
      selectedSuggestions = reviewed;
      void loadSuggestionDetail(ids[0]);
      suggestionsResource.refresh();
    } finally {
      isLoading = false;
    }
  }

  const handleAccept = () => review(CompressionLowBatchAction.Accept);
  const handleDismiss = () => review(CompressionLowBatchAction.Dismiss);
  const handleDelete = () => review(CompressionLowBatchAction.Delete);

  function selectNextSuggestion(previousIndex: number) {
    if (filteredSuggestions.length === 0) {
      activeSuggestion = null;
      suggestionDetail = null;
      brushDomain = null;
      lastClickedIndex = -1;
      return;
    }
    const nextIndex = Math.min(previousIndex, filteredSuggestions.length - 1);
    const nextSuggestion = filteredSuggestions[nextIndex];
    if (nextSuggestion?.id) {
      lastClickedIndex = nextIndex;
      selectedSuggestions = new Set([nextSuggestion.id]);
      loadSuggestionDetail(nextSuggestion.id);
    }
  }

  async function handleTriggerDetection() {
    if (!testStartDate) return;
    isLoading = true;
    detectionResult = null;
    try {
      const result = await triggerCompressionLowDetection({
        startDate: testStartDate,
        endDate: testEndDate || testStartDate,
      });
      detectionResult = result;
      suggestionsResource.refresh();
    } catch (err) {
      toast.error(mutationError(err));
    } finally {
      isLoading = false;
    }
  }

  function getStatusIcon(status: string | undefined) {
    switch (status?.toLowerCase()) {
      case "accepted":
        return Check;
      case "dismissed":
        return X;
      default:
        return Clock;
    }
  }

  function getStatusLabel(status: string | undefined): string {
    switch (status?.toLowerCase()) {
      case "accepted":
        return "Accepted";
      case "dismissed":
        return "Dismissed";
      default:
        return "Pending review";
    }
  }

  function getStatusFilterLabel(filter: string): string {
    switch (filter) {
      case "pending":
        return "Pending";
      case "accepted":
        return "Accepted";
      case "dismissed":
        return "Dismissed";
      default:
        return "All";
    }
  }

  const lowestText = (low: CompressionLowSuggestion | undefined) =>
    low?.lowestGlucose != null
      ? shownGlucose(low.lowestGlucose, low.lowestOutsideSensorRange)
      : "-";

  /** A drop to a reading past the range of the sensor was faster than its stand-in number gives. */
  const dropRateText = (low: CompressionLowSuggestion | undefined) =>
    low?.dropRate != null ? estimated(bgText(low.dropRate), !!low.lowestOutsideSensorRange) : "-";

  function timeOrDash(mills: number | undefined): string {
    return mills == null ? "—" : time(mills, { timeZone: reportTimeZone() });
  }

  function getConfidenceLabel(band: CompressionLowConfidenceBand | undefined): string {
    return band === CompressionLowConfidenceBand.High ? "High" : "Medium";
  }

  function getConfidenceVariant(
    band: CompressionLowConfidenceBand | undefined
  ): "default" | "secondary" {
    return band === CompressionLowConfidenceBand.High ? "default" : "secondary";
  }

  function formatNightOf(nightOf: string | Date): string {
    const date = nightDate(nightOf);
    const nextDay = timeDay.offset(date, 1);
    // `{ day, year }` has no CLDR pattern; ICU renders it as "2026 (day: 30)".
    return `Night of ${formatShortDate(date)} \u2013 ${formatShortDate(nextDay, true)}`;
  }

  const chartDateRange = $derived.by(() => {
    const entries = suggestionDetail?.entries;
    if (!entries || entries.length === 0) return null;
    const times = entries.filter((e) => e.mills != null).map((e) => e.mills!);
    if (times.length === 0) return null;
    return {
      from: new Date(Math.min(...times)),
      to: new Date(Math.max(...times)),
    };
  });

  function handleSelectionChange(domain: [Date, Date] | null) {
    brushDomain = domain;
  }

  const isPending = $derived(suggestionDetail?.suggestion?.status?.toLowerCase() === "pending");
  const DetailStatusIcon = $derived(getStatusIcon(suggestionDetail?.suggestion?.status));
</script>

{#if suggestionsResource.current}
  <div class="@container space-y-6">
    <div class="flex flex-col gap-3 @lg:flex-row @lg:items-center @lg:justify-between">
      <div class="flex items-center gap-4">
        <Button
          href="/reports/data-quality"
          variant="ghost"
          size="icon"
          aria-label="Back to data quality"
          class="print:hidden"
        >
          <ArrowLeft class="h-4 w-4" />
        </Button>
        <div>
          <p class="text-muted-foreground">
            {#if pendingCount > 0}
              {pendingCount} pending review
            {:else}
              <span class="print:hidden">Suspected false lows from pressure on the sensor</span>
            {/if}
          </p>
          {#if statusFilter !== "all"}
            <p class="hidden text-sm text-muted-foreground print:block">
              Status: {getStatusFilterLabel(statusFilter)}
            </p>
          {/if}
        </div>
      </div>
      {#if !page.data.isShareHost}
        <div class="flex shrink-0 items-center gap-2 print:hidden">
          <span class="text-sm text-muted-foreground">Status:</span>
          <Select
            type="single"
            value={statusFilter}
            onValueChange={(value) => {
              statusFilter = value;
              activeSuggestion = null;
              selectedSuggestions = new Set();
              suggestionDetail = null;
              lastClickedIndex = -1;
            }}
          >
            <SelectTrigger class="w-32">
              {statusFilter === "all"
                ? "All"
                : statusFilter.charAt(0).toUpperCase() + statusFilter.slice(1)}
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="all">All</SelectItem>
              <SelectItem value="pending">Pending</SelectItem>
              <SelectItem value="accepted">Accepted</SelectItem>
              <SelectItem value="dismissed">Dismissed</SelectItem>
            </SelectContent>
          </Select>
        </div>
      {/if}
    </div>

    <TimeZoneLine />

    {#if page.data.isShareHost}
      <!-- No share reads the suggestions, so an empty list says nothing. -->
      <NotAvailable />
    {:else if suggestions.length === 0}
      <EmptyState
        art="report-pages"
        variant="card"
        title="No compression lows detected yet"
        headingLevel={2}
        body="When compression lows are detected during your sleep, they will appear here."
        action={canReviewSuggestions ? runDetectionAction : undefined}
      />
      {#snippet runDetectionAction()}
        <div class="flex flex-col items-center gap-4 print:hidden">
          <div class="flex flex-col items-center gap-2 @sm:flex-row @sm:items-end">
            <div class="flex flex-col gap-1">
              <label for="start-date" class="text-sm text-muted-foreground">Start date</label>
              <Input id="start-date" type="date" bind:value={testStartDate} class="w-auto" />
            </div>
            <div class="flex flex-col gap-1">
              <label for="end-date" class="text-sm text-muted-foreground">
                End date (optional)
              </label>
              <Input
                id="end-date"
                type="date"
                bind:value={testEndDate}
                min={testStartDate}
                class="w-auto"
              />
            </div>
            <Button
              onclick={handleTriggerDetection}
              disabled={isLoading || !testStartDate}
              class="@sm:mt-5"
            >
              <RefreshCw class="mr-2 h-4 w-4 {isLoading ? 'animate-spin' : ''}" />
              Run detection
            </Button>
          </div>
          {#if detectionResult}
            <CompressionLowRunResult result={detectionResult} />
          {/if}
        </div>
      {/snippet}
    {:else if filteredSuggestions.length === 0}
      <EmptyState
        art="magnifying-glass"
        variant="card"
        title="No matching results"
        headingLevel={2}
        body="Try changing your filter criteria."
      />
    {:else}
      <!-- The row list is a selection control; print lists every night as a table instead. -->
      <div class="hidden print:block">
        <Table.Root>
          <Table.Header>
            <Table.Row>
              <Table.Head>Night</Table.Head>
              <Table.Head>Time</Table.Head>
              <Table.Head class="text-right">Lowest ({bgLabel()})</Table.Head>
              <Table.Head class="text-right">Drop rate ({bgLabel()}/min)</Table.Head>
              <Table.Head class="text-right">Recovery (minutes)</Table.Head>
              <Table.Head>Confidence</Table.Head>
              <Table.Head>Status</Table.Head>
            </Table.Row>
          </Table.Header>
          <Table.Body>
            {#each filteredSuggestions as suggestion (suggestion.id)}
              <Table.Row>
                <Table.Cell class="font-medium">
                  {suggestion.nightOf ? formatNightOf(suggestion.nightOf) : "Unknown date"}
                </Table.Cell>
                <Table.Cell class="tabular-nums">
                  {timeOrDash(suggestion.startMills)} - {timeOrDash(suggestion.endMills)}
                </Table.Cell>
                <Table.Cell class="text-right tabular-nums">
                  {lowestText(suggestion)}
                </Table.Cell>
                <Table.Cell class="text-right tabular-nums">
                  {dropRateText(suggestion)}
                </Table.Cell>
                <Table.Cell class="text-right tabular-nums">
                  {suggestion.recoveryMinutes ?? "-"}
                </Table.Cell>
                <Table.Cell>{getConfidenceLabel(suggestion.confidenceBand)}</Table.Cell>
                <Table.Cell>{getStatusLabel(suggestion.status)}</Table.Cell>
              </Table.Row>
            {/each}
          </Table.Body>
        </Table.Root>
      </div>

      <div class="grid gap-6 @3xl:grid-cols-3">
        <div class="max-h-[600px] space-y-2 overflow-y-auto pr-2 print:hidden">
          {#each filteredSuggestions as suggestion, index (suggestion.id)}
            {@const StatusIcon = getStatusIcon(suggestion.status)}
            {@const isSelected = suggestion.id ? selectedSuggestions.has(suggestion.id) : false}
            {@const isActive = suggestion.id === activeSuggestion}
            <!-- eslint-disable-next-line no-restricted-syntax -- list row region with shift-click range selection -->
            <button
              type="button"
              class="w-full text-left"
              onclick={(e) => handleItemClick(suggestion, index, e)}
            >
              <div
                class="flex items-center justify-between rounded-lg border p-3 transition-colors hover:bg-muted/50 {isActive
                  ? 'ring-2 ring-primary system-mark'
                  : isSelected
                    ? 'ring-2 ring-primary/50 bg-primary/5 system-mark'
                    : ''}"
              >
                <div class="flex items-center gap-3">
                  <span
                    class="review-status flex shrink-0 items-center"
                    data-status={suggestion.status?.toLowerCase() ?? ""}
                  >
                    <StatusIcon class="size-4" aria-hidden="true" />
                    <span class="sr-only">{getStatusLabel(suggestion.status)}</span>
                  </span>
                  <div>
                    <p class="font-medium">
                      {suggestion.nightOf ? formatNightOf(suggestion.nightOf) : "Unknown date"}
                    </p>
                    <p class="text-sm text-muted-foreground">
                      {timeOrDash(suggestion.startMills)} - {timeOrDash(suggestion.endMills)}
                    </p>
                  </div>
                </div>
                <Badge variant={getConfidenceVariant(suggestion.confidenceBand)}>
                  {getConfidenceLabel(suggestion.confidenceBand)}
                </Badge>
              </div>
            </button>
          {/each}
        </div>

        <div class="@3xl:col-span-2">
          {#if suggestionDetail}
            <Card>
              <CardHeader>
                <div class="flex flex-wrap items-center justify-between gap-2">
                  <CardTitle>
                    {suggestionDetail.suggestion?.nightOf
                      ? formatNightOf(suggestionDetail.suggestion.nightOf)
                      : "Unknown"}
                  </CardTitle>
                  <div
                    class="review-status flex items-center gap-1.5"
                    data-status={suggestionDetail.suggestion?.status?.toLowerCase() ?? ""}
                  >
                    <DetailStatusIcon class="size-4" aria-hidden="true" />
                    <span class="text-sm font-medium">
                      {getStatusLabel(suggestionDetail.suggestion?.status)}
                    </span>
                  </div>
                </div>
              </CardHeader>
              <CardContent>
                {#if
                  suggestionDetail?.entries && suggestionDetail.entries.length > 0 && chartDateRange
                }
                  <ReportGlucoseChart
                    class="mb-6"
                    from={chartDateRange.from}
                    to={chartDateRange.to}
                    selectionDomain={brushDomain}
                    onSelectionChange={
                      isPending && canReviewSuggestions ? handleSelectionChange : undefined
                    }
                  />
                {/if}

                <dl class="m-0 mb-6 grid grid-cols-3 divide-x divide-border border-y border-border">
                  <div class="py-3 pr-2 @md:pr-4">
                    <dt class="text-sm text-muted-foreground">Lowest ({bgLabel()})</dt>
                    <dd class="m-0 mt-1 text-lg font-semibold tabular-nums">
                      {lowestText(suggestionDetail.suggestion)}
                    </dd>
                  </div>
                  <div class="px-2 py-3 @md:px-4">
                    <dt class="text-sm text-muted-foreground">Drop Rate ({bgLabel()}/min)</dt>
                    <dd class="m-0 mt-1 text-lg font-semibold tabular-nums">
                      {dropRateText(suggestionDetail.suggestion)}
                    </dd>
                  </div>
                  <div class="py-3 pl-2 @md:pl-4">
                    <dt class="text-sm text-muted-foreground">Recovery (min)</dt>
                    <dd class="m-0 mt-1 text-lg font-semibold tabular-nums">
                      {suggestionDetail.suggestion?.recoveryMinutes ?? "-"}
                    </dd>
                  </div>
                </dl>
                {#if suggestionDetail.suggestion?.lowestOutsideSensorRange}
                  <p class="-mt-4 mb-6 text-xs text-muted-foreground">
                    ≈ shows an estimate. The sensor showed LOW, so the drop can be faster.
                  </p>
                {/if}

                {#if brushDomain}
                  <SelectedRange
                    class="mb-6 border-b border-border pb-4"
                    domain={brushDomain}
                    label={isPending ? "Selected range" : "Marked range"}
                    adjustable={isPending && canReviewSuggestions}
                  />
                {/if}

                {#if canReviewSuggestions && (isPending || isBulkMode)}
                  <p class="mb-4 text-sm text-muted-foreground print:hidden">
                    If you accept a compression low, statistics do not use the readings in its
                    period. Nocturne keeps the readings, and alerts still use them.
                  </p>
                {/if}

                {#if isBulkMode && canReviewSuggestions}
                  <div
                    class="mb-4 flex flex-wrap items-center justify-between gap-2 border-b border-border pb-3 print:hidden"
                  >
                    <span class="text-sm font-medium">{selectionCount} selected</span>
                    <div class="flex flex-wrap gap-2">
                      <Button size="sm" onclick={handleAccept} disabled={isLoading}>
                        <Check class="mr-1 h-3 w-3" />
                        Accept all
                      </Button>
                      <Button
                        size="sm"
                        variant="outline"
                        onclick={handleDismiss}
                        disabled={isLoading}
                      >
                        <X class="mr-1 h-3 w-3" />
                        Dismiss all
                      </Button>
                      <Button
                        size="sm"
                        variant="destructive"
                        onclick={handleDelete}
                        disabled={isLoading}
                      >
                        <Trash2 class="mr-1 h-3 w-3" />
                        Delete all
                      </Button>
                    </div>
                  </div>
                {/if}

                {#if !isBulkMode && canReviewSuggestions}
                  {#if isPending}
                    <div class="flex flex-wrap gap-2 @md:gap-4 print:hidden">
                      <Button
                        class="flex-1"
                        onclick={handleAccept}
                        disabled={isLoading || !brushDomain}
                      >
                        <Check class="mr-2 h-4 w-4" />
                        Accept
                      </Button>
                      <Button
                        variant="outline"
                        class="flex-1"
                        onclick={handleDismiss}
                        disabled={isLoading}
                      >
                        <X class="mr-2 h-4 w-4" />
                        Dismiss
                      </Button>
                      <Button
                        variant="destructive"
                        class="flex-1"
                        onclick={handleDelete}
                        disabled={isLoading}
                      >
                        <Trash2 class="mr-2 h-4 w-4" />
                        Delete
                      </Button>
                    </div>
                  {:else}
                    <div class="flex flex-wrap gap-2 @md:gap-4 print:hidden">
                      <Button
                        variant="destructive"
                        class="flex-1"
                        onclick={handleDelete}
                        disabled={isLoading}
                      >
                        <Trash2 class="mr-2 h-4 w-4" />
                        Delete
                      </Button>
                    </div>
                  {/if}
                {/if}
              </CardContent>
            </Card>
          {:else}
            <Card>
              <CardContent class="py-12 text-center">
                <p class="text-muted-foreground">Select a compression low to view details</p>
              </CardContent>
            </Card>
          {/if}
        </div>
      </div>
    {/if}
  </div>
{/if}

<style>
  /* Review status is a backend enum; the colour comes from the theme's status
	   vars keyed off data-status. Anything not yet reviewed uses the default. */
  .review-status {
    color: var(--status-warning);
  }
  .review-status[data-status="accepted"] {
    color: var(--status-normal);
  }
  .review-status[data-status="dismissed"] {
    color: var(--muted-foreground);
  }
  @media print {
    .review-status,
    .review-status[data-status] {
      color: var(--foreground);
    }
  }
</style>
