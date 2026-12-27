<script lang="ts">
  /**
   * One day with readings the sensor marked invalid, or periods a person marked as not accurate:
   * its episodes, and the day's chart when it is the expanded day. A caller with glucose write
   * marks a period by dragging the chart's handles, and changes or removes a mark the same way.
   */
  import { getRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { toast } from "svelte-sonner";
  import Pencil from "@lucide/svelte/icons/pencil";
  import Trash2 from "@lucide/svelte/icons/trash-2";
  import {
    createMark,
    deleteMark,
    updateMark,
  } from "#lib/api/generated/erroneousReadings.generated.remote.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import * as Table from "#lib/components/ui/table/index.js";
  import {
    ErroneousEpisodeKind,
    type ErroneousReadingEpisode,
    type ErroneousReadingsDay,
  } from "#lib/api/index.js";
  import { bgEdges, bgLabel, formatLocale, time, bgText } from "#lib/utils/formatting.js";
  import ReportGlucoseChart from "#lib/components/reports/ReportGlucoseChart.svelte";
  import SelectedRange from "#lib/components/reports/SelectedRange.svelte";
  import { BgCheckMarkers, BgCheckSwatch } from "@nocturne/charts";
  import EpisodeBands from "./EpisodeBands.svelte";
  import ChartSummary from "#lib/components/charts/ChartSummary.svelte";
  import { daySummary } from "./days.svelte";
  import { exclusionWriteError, isBeforeLastDay, offerUndo } from "./exclusion-writes.svelte";
  import { minutes } from "./format";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    day: ErroneousReadingsDay;
    expanded: boolean;
    onExpand: () => void;
    /** True once the chart's data has arrived, false again when the chart closes. */
    onChartReady?: (ready: boolean) => void;
    /**
     * False when the caller cannot read glucose: then nothing is known of the readings after a
     * note.
     */
    readingsIncluded?: boolean;
    /** True when the caller has glucose write, which marking needs. */
    canMark?: boolean;
    /** True when the caller can see the last 24 hours only, so a changed mark must end in them. */
    limitedToLastDay?: boolean;
    /** Called after a mark is made, changed or removed. */
    onMarksChanged?: () => void;
  }

  let {
    day,
    expanded,
    onExpand,
    onChartReady,
    readingsIncluded = true,
    canMark = false,
    limitedToLastDay = false,
    onMarksChanged,
  }: Props = $props();

  const zone = getRecordZone();

  /** The period the chart's handles select: a new mark when id is null, else the mark being changed. */
  let editing = $state<{ id: string | null; domain: [Date, Date] } | null>(null);
  let saving = $state(false);

  $effect(() => {
    if (expanded)
      return () => {
        onChartReady?.(false);
        editing = null;
      };
  });

  const MINUTE_MS = 60_000;

  const episodes = $derived(day.episodes ?? []);
  // The API names the patient's date; read at noon UTC, it names the same day in any zone.
  const title = $derived(
    new Date(`${day.date}T12:00:00Z`).toLocaleDateString(formatLocale(), {
      timeZone: "UTC",
      weekday: "long",
      month: "short",
      day: "numeric",
    })
  );
  /**
   * A mark by its id; any other episode by its kind and start, and its place for two that start
   * together.
   */
  function episodeKey(e: ErroneousReadingEpisode, index: number): string {
    return e.kind === ErroneousEpisodeKind.Marked && e.id
      ? `mark-${e.id}`
      : `${e.kind}-${e.startMills}-${index}`;
  }

  const marks = $derived(episodes.filter((e) => e.kind === ErroneousEpisodeKind.Marked));
  const hasMarks = $derived(marks.length > 0);
  /** Where a period with no end stops on this day's chart: the end of the day, or now on today. */
  const openEnd = $derived(Math.min(day.toMills ?? 0, Date.now()));
  // The API sends a null id on an episode that is not a mark, so only a mark's
  // own id leaves its band out while the handles move it.
  const spans = $derived(
    episodes
      .map((e, index) => ({ e, key: episodeKey(e, index) }))
      .filter(({ e }) => !(editing?.id != null && e.id === editing.id))
      .map(({ e, key }) => ({
        key,
        from: e.startMills ?? 0,
        to: bandEnd(e),
        marked: e.kind === ErroneousEpisodeKind.Marked,
        open: hasNoEnd(e),
      }))
  );
  const markBands = $derived(spans.filter((s) => s.marked).length);
  const sensorBands = $derived(spans.length - markBands);
  const openBands = $derived(spans.filter((s) => s.open).length);
  const endsInFuture = $derived(editing != null && editing.domain[1].getTime() > Date.now());
  const endsTooEarly = $derived(
    limitedToLastDay && editing?.id != null && isBeforeLastDay(editing.domain[1].getTime())
  );

  /**
   * True for a stored span with no end, which statistics leave out from its start on. A note with
   * no end only waits for the next reading.
   */
  function hasNoEnd(e: ErroneousReadingEpisode): boolean {
    return (
      e.endMills == null &&
      (e.kind === ErroneousEpisodeKind.Marked || e.kind === ErroneousEpisodeKind.Span)
    );
  }

  function bandEnd(e: ErroneousReadingEpisode): number {
    const start = e.startMills ?? 0;
    return e.endMills ?? (hasNoEnd(e) ? Math.max(openEnd, start) : start);
  }

  function marked(at: number): boolean {
    return marks.some((m) => (m.startMills ?? 0) <= at && at < (m.endMills ?? Infinity));
  }

  /**
   * The first sensor episode of the day that no mark covers yet, else an hour in the middle of the
   * day so far.
   */
  function firstPeriod(): [Date, Date] {
    const first = episodes.find(
      (e) => e.kind !== ErroneousEpisodeKind.Marked && e.startMills != null && !marked(e.startMills)
    );
    if (first?.startMills != null) {
      const end = Math.max(first.endMills ?? first.startMills, first.startMills + 15 * MINUTE_MS);
      return [new Date(first.startMills), new Date(end)];
    }
    const from = day.fromMills ?? 0;
    const to = Math.max(from + 60 * MINUTE_MS, Math.min(day.toMills ?? 0, Date.now()));
    const middle = (from + to) / 2;
    return [new Date(middle - 30 * MINUTE_MS), new Date(middle + 30 * MINUTE_MS)];
  }

  function startMarking(id: string | null, domain: [Date, Date]) {
    if (!expanded) onExpand();
    editing = { id, domain };
  }

  async function save() {
    if (!editing) return;
    const { id, domain } = editing;
    const request = {
      startMills: domain[0].getTime(),
      endMills: domain[1].getTime(),
    };
    saving = true;
    try {
      if (id) await updateMark({ id, request });
      else await createMark(request);
      editing = null;
      onMarksChanged?.();
    } catch (err) {
      toast.error(exclusionWriteError(err));
    } finally {
      saving = false;
    }
  }

  async function remove(id: string) {
    saving = true;
    try {
      await deleteMark(id);
      if (editing?.id === id) editing = null;
      onMarksChanged?.();
      offerUndo("The mark is removed.", id, () => onMarksChanged?.());
    } catch (err) {
      toast.error(exclusionWriteError(err));
    } finally {
      saving = false;
    }
  }

  function period(episode: ErroneousReadingEpisode): string {
    const start = new Date(episode.startMills ?? 0);
    const end = episode.endMills != null ? new Date(episode.endMills) : null;
    const at = (date: Date) => time(date, { timeZone: zone.current });
    return end && end.getTime() !== start.getTime() ? `${at(start)}–${at(end)}` : at(start);
  }

  function values(episode: ErroneousReadingEpisode): string {
    const { minMgdl: low, maxMgdl: high } = episode;
    if (low == null || high == null) return "-";
    return low === high ? bgText(low) : bgEdges(low, high);
  }

  function withoutReadings(episode: ErroneousReadingEpisode): string {
    if (episode.kind === ErroneousEpisodeKind.Span)
      return episode.source
        ? `No readings: sensor error from ${episode.source}`
        : "No readings: sensor error";
    if (!readingsIncluded) return "Trio reported a sensor problem";
    return episode.endMills != null
      ? "No readings: Trio reported a sensor problem until the next reading"
      : "No readings: Trio reported a sensor problem, with no reading after it yet";
  }
</script>

<!-- app.css lets a card holding a table flow across pages. A day's card is shorter than a page,
     so it moves whole instead, keeping its chart in one piece. -->
<Card class="break-inside-avoid!">
  <CardHeader class="flex flex-row items-start justify-between gap-4">
    <div class="space-y-1.5">
      <CardTitle>{title}</CardTitle>
      <CardDescription>{daySummary(day)}</CardDescription>
    </div>
    <div class="flex shrink-0 gap-2 print:hidden">
      {#if canMark && !editing}
        <Button variant="outline" size="sm" onclick={() => startMarking(null, firstPeriod())}>
          Mark a period
        </Button>
      {/if}
      {#if !expanded}
        <Button variant="outline" size="sm" onclick={onExpand}>Show chart</Button>
      {/if}
    </div>
  </CardHeader>
  <CardContent>
    {#if expanded}
      <ChartSummary
        text={`Glucose chart for the day with ${plural(sensorBands, ["# shaded sensor error episode", "# shaded sensor error episodes"])}.${markBands > 0 ? ` ${plural(markBands, ["# marked period is shaded.", "# marked periods are shaded."])}` : ""}${openBands > 0 ? ` ${plural(openBands, ["# shaded period has no end.", "# shaded periods have no end."])}` : ""}`}
      />
      <ReportGlucoseChart
        from={new Date(day.fromMills ?? 0)}
        to={new Date(day.toMills ?? 0)}
        insulin={false}
        selectionDomain={editing?.domain ?? null}
        onSelectionChange={
          editing
            ? (domain) => {
                if (editing && domain) editing.domain = domain;
              }
            : undefined
        }
        onSettled={() => onChartReady?.(true)}
      >
        {#snippet under()}
          <EpisodeBands {spans} />
        {/snippet}
        {#snippet over()}
          <BgCheckMarkers outlined />
        {/snippet}
        {#snippet key()}
          {#if sensorBands > 0}
            <span class="flex items-center gap-1">
              <svg class="h-3 w-3" viewBox="0 0 12 12" aria-hidden="true">
                <rect width="12" height="12" class="fill-muted-foreground/15" />
              </svg>
              Episode
            </span>
          {/if}
          {#if hasMarks}
            <span class="flex items-center gap-1">
              <svg class="h-3 w-3" viewBox="0 0 12 12" aria-hidden="true">
                <rect width="12" height="12" class="fill-warning/20" />
              </svg>
              Marked as not accurate
            </span>
          {/if}
          <span class="flex items-center gap-1"><BgCheckSwatch />Finger stick</span>
        {/snippet}
      </ReportGlucoseChart>

      {#if editing}
        <div
          class="mt-4 flex flex-wrap items-end justify-between gap-4 border-b border-border pb-4 print:hidden"
        >
          <SelectedRange
            domain={editing.domain}
            label={editing.id ? "Marked period" : "Period to mark"}
            adjustable
          />
          <div class="flex gap-2">
            <Button variant="outline" size="sm" disabled={saving} onclick={() => (editing = null)}>
              Cancel
            </Button>
            <Button size="sm" disabled={saving || endsInFuture || endsTooEarly} onclick={save}>
              {editing.id ? "Save" : "Mark as not accurate"}
            </Button>
          </div>
        </div>
        {#if endsInFuture}
          <p class="mt-2 text-sm text-destructive print:hidden">
            The period must not end after the current time. Move the end handle to the left.
          </p>
        {:else if endsTooEarly}
          <p class="mt-2 text-sm text-destructive print:hidden">
            You can see the last 24 hours only. The end of the period must be in the last 24 hours.
          </p>
        {/if}
        <p class="mt-2 text-sm text-muted-foreground print:hidden">
          Statistics, including the time in range on the dashboard, do not use the readings in a
          marked period. Nocturne keeps the readings. Alerts and the glucose chart still use them.
        </p>
      {/if}
    {/if}

    {#if episodes.length > 0}
      <Table.Root class={expanded ? "mt-4" : undefined}>
        <Table.Header>
          <Table.Row>
            <Table.Head>Time</Table.Head>
            <Table.Head class="text-right">Invalid readings</Table.Head>
            <Table.Head class="text-right">Values ({bgLabel()})</Table.Head>
            <Table.Head class="text-right">Not counted</Table.Head>
            <Table.Head>Sensor state</Table.Head>
            {#if canMark && hasMarks}
              <Table.Head class="print:hidden">
                <span class="sr-only">Actions</span>
              </Table.Head>
            {/if}
          </Table.Row>
        </Table.Header>
        <Table.Body>
          {#each episodes as episode, index (episodeKey(episode, index))}
            <Table.Row>
              <Table.Cell class="tabular-nums">
                {period(episode)}{#if hasNoEnd(episode)}
                  <span class="text-muted-foreground">· No end</span>
                  {#if canMark && episode.kind === ErroneousEpisodeKind.Marked}
                    <p class="text-xs whitespace-normal text-muted-foreground print:hidden">
                      To set an end, use the list “Periods with no end”.
                    </p>
                  {/if}
                {/if}
              </Table.Cell>
              {#if episode.kind === ErroneousEpisodeKind.Readings}
                <Table.Cell class="text-right tabular-nums">
                  {episode.invalidCount}{#if (episode.uncertainCount ?? 0) > 0}
                    <span class="text-muted-foreground">· {episode.uncertainCount} uncertain</span>
                  {/if}
                </Table.Cell>
                <Table.Cell class="text-right tabular-nums">{values(episode)}</Table.Cell>
                <Table.Cell class="text-right tabular-nums">
                  {minutes(episode.excludedMinutes ?? 0)}
                </Table.Cell>
              {:else if episode.kind === ErroneousEpisodeKind.Marked}
                <Table.Cell colspan={2} variant="muted">Marked as not accurate</Table.Cell>
                <Table.Cell class="text-right tabular-nums">
                  {minutes(episode.excludedMinutes ?? 0)}
                </Table.Cell>
              {:else}
                <Table.Cell colspan={3} variant="muted">{withoutReadings(episode)}</Table.Cell>
              {/if}
              <Table.Cell>
                <span class="font-mono text-xs">{(episode.sensorStatuses ?? []).join(", ")}</span>
              </Table.Cell>
              {#if canMark && hasMarks}
                <Table.Cell class="text-right print:hidden">
                  {#if episode.kind === ErroneousEpisodeKind.Marked && episode.id}
                    {@const id = episode.id}
                    <div class="flex justify-end gap-1">
                      <!-- The handles reach the end of this day only, so a period with no end gets
                           its end in OpenExclusions. -->
                      {#if !hasNoEnd(episode)}
                        <Button
                          variant="ghost"
                          size="icon-sm"
                          aria-label="Change the marked period"
                          disabled={saving}
                          onclick={() =>
                            startMarking(id, [
                              new Date(episode.startMills ?? 0),
                              new Date(episode.endMills ?? 0),
                            ])
                          }
                        >
                          <Pencil class="h-4 w-4" />
                        </Button>
                      {/if}
                      <Button
                        variant="ghost"
                        size="icon-sm"
                        aria-label="Remove the mark"
                        disabled={saving}
                        onclick={() => remove(id)}
                      >
                        <Trash2 class="h-4 w-4" />
                      </Button>
                    </div>
                  {/if}
                </Table.Cell>
              {/if}
            </Table.Row>
          {/each}
        </Table.Body>
      </Table.Root>
    {/if}
  </CardContent>
</Card>
