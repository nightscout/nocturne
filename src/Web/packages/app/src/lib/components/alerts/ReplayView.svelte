<script lang="ts">
  import { unnamedLabel } from "./alert-labels.svelte";
  import { onDestroy, untrack } from "svelte";
  import { expoOut } from "svelte/easing";
  import { prefersReducedMotion } from "svelte/motion";
  import { fly } from "svelte/transition";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import CheckCircle2 from "@lucide/svelte/icons/circle-check";
  import BellOff from "@lucide/svelte/icons/bell-off";
  import Bell from "@lucide/svelte/icons/bell";
  import { Tooltip } from "layerchart";
  import {
    AlertReplayEventKind,
    type AlertReplayResult,
    type AlertReplayEvent,
    type AlertRuleResponse,
  } from "@nocturne/api-client";
  import { indexBy } from "#lib/utils/collections.js";
  import { time } from "#lib/utils/formatting.js";
  import type { ChartDataView } from "@nocturne/charts";
  import { alertSpans, isEnd, isSilent } from "./replaySpans";
  import { severityVar } from "./severity";
  import { severityLabel } from "./severityLabel.svelte";
  import ReplayChartPlot from "./ReplayChartPlot.svelte";
  import PlaybackStrip from "./PlaybackStrip.svelte";
  import RuleSidebar from "./RuleSidebar.svelte";
  import { TruthLog, assignNodeIds } from "./replayTruth";
  import { FactSnapshotLog } from "./factSnapshot";
  import { legendForRules } from "./replaySeries";
  import { conditionBody, nodeFromApi, type ConditionNode } from "./types";

  interface Props {
    result: AlertReplayResult;
    /** The rules the replay ran or left out by a switch, for the sidebar. */
    rules: AlertRuleResponse[];
    /** Every rule that a condition of `rules` can name, when there are more than `rules`. */
    namedRules?: AlertRuleResponse[];
    /** Pinned to the top of the sidebar with an "(editing)" marker. */
    editingRuleId?: string;
    /** Stands in for the saved tree of `editingRuleId`, so unsaved rows show in the sidebar. */
    editingTree?: ConditionNode;
    /**
     * Builds the chart for the replay window; called again when the window changes. Call
     * `onSettled` once the read finishes, with data or with an error.
     */
    chartEngine: (options: {
      range: { from: Date; to: Date };
      onSettled: () => void;
    }) => ChartDataView;
    onSelectionChange?: (domain: [Date, Date] | null) => void;
    /** Draw glucose and only the series the rules read, rather than every series. */
    seriesFromRules?: boolean;
    /** Every rule starts expanded, with no switch to leave it out. */
    fixedRules?: boolean;
    /** The rules switched off in the sidebar. The replay has to run again without them. */
    disabledRuleIds?: Set<string>;
    /** The address the chart's time label links to. */
    timeHref?: (time: Date | undefined) => string;
  }

  let {
    result,
    rules,
    namedRules = rules,
    editingRuleId,
    editingTree,
    chartEngine,
    onSelectionChange,
    seriesFromRules = false,
    fixedRules = false,
    disabledRuleIds = $bindable(new Set()),
    timeHref,
  }: Props = $props();

  // The rule under edit substitutes its in-memory tree so the sidebar reflects
  // the editor rather than the saved version.
  const parsedTrees = $derived(
    rules.flatMap((r) => {
      const { conditionType, conditionParams } =
        editingRuleId && r.id === editingRuleId && editingTree ? conditionBody(editingTree) : r;
      // A copy: nodeFromApi writes into the tree, which can be the editor's own state.
      const tree = nodeFromApi(conditionType, $state.snapshot(conditionParams));
      return r.id && tree ? [{ id: r.id, tree }] : [];
    })
  );
  const treeByRule = $derived(
    indexBy(
      parsedTrees,
      (t) => t.id,
      (t) => t.tree
    )
  );
  const nodeIdsByRule = $derived(
    indexBy(
      parsedTrees,
      (t) => t.id,
      (t) => assignNodeIds(t.tree)
    )
  );
  const truthLog = $derived(new TruthLog(result.truthsByRule ?? {}));
  const factLog = $derived(new FactSnapshotLog(result.factTimelines ?? {}));
  const legend = $derived(
    seriesFromRules ? legendForRules(parsedTrees.map((t) => t.tree)) : undefined
  );

  const xDomain = $derived.by<[Date, Date] | undefined>(() => {
    if (!result.windowStart || !result.windowEnd) return undefined;
    return [new Date(result.windowStart), new Date(result.windowEnd)];
  });
  const windowKey = $derived(xDomain ? `${xDomain[0].getTime()}-${xDomain[1].getTime()}` : "");

  type Marker = { ev: AlertReplayEvent; tMs: number };

  // Falls back to the severity label for legacy events that pre-date the discriminator.
  function kindLabel(ev: AlertReplayEvent): string {
    switch (ev.kind) {
      case AlertReplayEventKind.AutoResolved:
        return "Resolved";
      case AlertReplayEventKind.Closed:
        return "Ended";
      case AlertReplayEventKind.SuppressedByDnd:
        return "DND";
      case AlertReplayEventKind.Superseded:
        return "Silent";
      case AlertReplayEventKind.Fired:
      default:
        return severityLabel(ev.severity);
    }
  }

  const markers = $derived.by<Marker[]>(() => {
    if (!xDomain) return [];
    const startMs = xDomain[0].getTime();
    const endMs = xDomain[1].getTime();
    return (result.events ?? [])
      .map((ev) => {
        const t = ev.at ? new Date(ev.at).getTime() : NaN;
        if (!Number.isFinite(t) || t < startMs || t > endMs) return null;
        return { ev, tMs: t };
      })
      .filter((m): m is Marker => m !== null);
  });

  // ---- Manual playback (rAF) ----
  // rAF instead of Tween so we can reason about pause/scrub deterministically.
  // BASE_ANIMATION_MS is the wall-clock time for a 1x sweep across the window;
  // the active duration is BASE / speed.
  const BASE_ANIMATION_MS = 12_000;
  let speed = $state<number>(1);
  const animationMs = $derived(BASE_ANIMATION_MS / speed);

  let playPct = $state(0);
  let maxPct = $state(0);
  let playing = $state(false);
  let rafId: number | null = null;
  let lastTs: number | null = null;

  function tick(ts: number): void {
    if (!playing) {
      rafId = null;
      return;
    }
    if (lastTs == null) lastTs = ts;
    const dt = ts - lastTs;
    lastTs = ts;
    const next = Math.min(100, playPct + (dt / animationMs) * 100);
    playPct = next;
    if (next > maxPct) maxPct = next;
    if (next >= 100) {
      playing = false;
      rafId = null;
      lastTs = null;
      return;
    }
    rafId = requestAnimationFrame(tick);
  }

  function play(): void {
    if (playing) return;
    if (playPct >= 100) {
      playPct = 0;
      maxPct = 0;
    }
    playing = true;
    lastTs = null;
    rafId = requestAnimationFrame(tick);
  }

  function pause(): void {
    playing = false;
    if (rafId != null) cancelAnimationFrame(rafId);
    rafId = null;
    lastTs = null;
  }

  function togglePlayback(): void {
    if (playing) pause();
    else play();
  }

  function resetPlayback(): void {
    pause();
    playPct = 0;
    maxPct = 0;
  }

  function seek(pct: number): void {
    pause();
    playPct = Math.max(0, Math.min(100, pct));
    if (playPct > maxPct) maxPct = playPct;
  }

  // A new window plays from its start once its chart has data, so the playhead
  // never sweeps ahead of the trace. A new result over the same window keeps
  // the playhead where it is. A failed read stops playback and rewinds: the chart shows its error.
  let readyWindow = $state<string | null>(null);
  $effect(() => {
    if (readyWindow === windowKey && windowKey) {
      untrack(() => {
        resetPlayback();
        play();
      });
    }
  });

  onDestroy(() => pause());

  const isEmpty = $derived(markers.length === 0);

  const currentTimeMs = $derived.by<number | null>(() => {
    if (!xDomain) return null;
    const [s, e] = xDomain;
    return s.getTime() + ((e.getTime() - s.getTime()) * playPct) / 100;
  });

  const currentDate = $derived(currentTimeMs != null ? new Date(currentTimeMs) : null);

  const firedMarkers = $derived(
    currentTimeMs != null ? markers.filter((m) => m.tMs <= currentTimeMs) : []
  );

  const events = $derived(markers.map((m) => m.ev));
  const reachedSpans = $derived(currentTimeMs != null ? alertSpans(events, currentTimeMs) : []);
  const windowSpans = $derived(xDomain ? alertSpans(events, xDomain[1].getTime()) : []);

  // The list grows as the playhead passes each event. Once it is taller than its space it
  // follows the newest one, so the event that just happened is always in view.
  let eventList = $state<HTMLDivElement>();
  $effect(() => {
    const count = firedMarkers.length;
    const list = eventList;
    if (!list || count === 0) return;
    list.scrollTo({
      top: list.scrollHeight,
      behavior: prefersReducedMotion.current ? "auto" : "smooth",
    });
  });

  // Replay events land where live evaluated a reading (its arrival, usually
  // within seconds of its point), or between readings where a rule changes
  // with the clock. Half a 5-minute reading interval catches the events of the
  // hovered point without bleeding into neighbouring ones; an event of a late
  // upload or inside a gap shows as its marker and in the list.
  const TOOLTIP_HALF_WINDOW_MS = 2.5 * 60 * 1000;
  function eventsNear(at: Date): Marker[] {
    const t = at.getTime();
    return markers.filter((m) => Math.abs(m.tMs - t) <= TOOLTIP_HALF_WINDOW_MS);
  }
</script>

{#snippet replayTooltipExtras({ time: at }: { time: Date })}
  {@const nearby = eventsNear(at)}
  {#each nearby as m, i (`${m.ev.ruleId ?? "x"}:${m.tMs}:${m.ev.kind ?? ""}:${i}`)}
    <Tooltip.Item
      label={kindLabel(m.ev)}
      value={m.ev.ruleName ?? unnamedLabel()}
      color={severityVar(m.ev.severity)}
      class="font-medium"
    />
  {/each}
{/snippet}

{#if xDomain}
  <div
    class="grid gap-4 @2xl:min-h-0 @2xl:flex-1 @2xl:grid-cols-[minmax(0,1fr)_280px] @2xl:items-stretch @4xl:grid-cols-[minmax(0,1fr)_320px]"
  >
    <!-- Chart + playback + events list (left on wide containers, full width on narrow) -->
    <div class="flex min-w-0 min-h-0 flex-col gap-4">
      <div class="rounded-md border bg-background p-1">
        {#key windowKey}
          {@const key = windowKey}
          <ReplayChartPlot
            range={{ from: xDomain[0], to: xDomain[1] }}
            {chartEngine}
            heightClass="h-[280px]"
            onSettled={(failed) => {
              if (failed) resetPlayback();
              else readyWindow = key;
            }}
            {legend}
            {onSelectionChange}
            overlay={{
              firedMarkers,
              spans: reachedSpans,
              currentDate,
              highlightRuleId: editingRuleId,
            }}
            tooltip={{ tooltipExtras: replayTooltipExtras, timeHref }}
          />
        {/key}
      </div>

      <PlaybackStrip
        {playing}
        {playPct}
        {maxPct}
        {currentDate}
        bind:speed
        highlightRuleId={editingRuleId}
        events={markers.map((m) => ({
          tMs: m.tMs,
          severity: m.ev.severity,
          ruleId: m.ev.ruleId ?? undefined,
          kind: m.ev.kind,
        }))}
        spans={windowSpans}
        windowStartMs={xDomain[0].getTime()}
        windowEndMs={xDomain[1].getTime()}
        onPlayPause={togglePlayback}
        onReset={resetPlayback}
        onSeek={seek}
      />

      {#if isEmpty}
        <div
          class="@2xl:flex-1 @2xl:min-h-0 rounded-md border bg-muted/30 px-4 py-6 text-center text-sm text-muted-foreground"
        >
          No events would have fired in this window.
        </div>
      {:else if firedMarkers.length === 0}
        <div
          class="@2xl:flex-1 @2xl:min-h-0 rounded-md border border-dashed py-6 text-center text-xs text-muted-foreground"
        >
          No events yet. The playhead is at the start of the window.
        </div>
      {:else}
        <div
          bind:this={eventList}
          data-testid="replay-events"
          class="max-h-72 overflow-y-auto rounded-md border divide-y @2xl:max-h-none @2xl:flex-1 @2xl:min-h-0"
        >
          {#each firedMarkers as m, i (`${m.ev.ruleId ?? "x"}:${m.tMs}:${m.ev.kind ?? ""}:${i}`)}
            {@const dimmed = currentTimeMs != null && m.tMs > currentTimeMs}
            {@const isResolved = isEnd(m.ev.kind)}
            {@const isSuppressed = isSilent(m.ev.kind)}
            {@const isEditing = !!editingRuleId && m.ev.ruleId === editingRuleId}
            <div
              class="flex items-center gap-3 px-3 py-2 text-sm transition-opacity duration-150 {isEditing
                ? 'bg-primary/5 font-medium system-mark'
                : ''}"
              class:opacity-40={dimmed}
              class:text-muted-foreground={isSuppressed}
              data-editing={isEditing}
              in:fly={{ y: 8, duration: prefersReducedMotion.current ? 0 : 220, easing: expoOut }}
            >
              {#if isResolved}
                <CheckCircle2
                  class="h-3.5 w-3.5 shrink-0 text-(--severity)"
                  style="--severity: {severityVar(m.ev.severity)}"
                  aria-hidden="true"
                />
              {:else if isSuppressed}
                <BellOff class="h-3.5 w-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
              {:else}
                <Bell
                  class="h-3.5 w-3.5 shrink-0 text-(--severity)"
                  style="--severity: {severityVar(m.ev.severity)}"
                  aria-hidden="true"
                />
              {/if}
              <span class="font-mono text-xs text-muted-foreground tabular-nums w-16 shrink-0">
                {m.ev.at ? time(new Date(m.ev.at)) : ""}
              </span>
              <Badge variant="outline" class="shrink-0">
                {kindLabel(m.ev)}
              </Badge>
              <span class="flex-1 min-w-0 truncate">
                {m.ev.ruleName ?? unnamedLabel()}
              </span>
              {#if isEditing}
                <Badge>This alert</Badge>
              {/if}
            </div>
          {/each}
        </div>
      {/if}
    </div>

    <!-- Rule sidebar (right on wide containers, stacked under on narrow) -->
    {#if currentTimeMs != null}
      <div class="@2xl:min-h-0 @2xl:overflow-y-auto">
        <RuleSidebar
          {rules}
          {editingRuleId}
          {treeByRule}
          {nodeIdsByRule}
          {truthLog}
          {factLog}
          {currentTimeMs}
          expanded={fixedRules}
          toggleable={!fixedRules}
          bind:disabledRuleIds
          availableRules={namedRules
            .filter((r): r is AlertRuleResponse & { id: string } => !!r.id)
            .map((r) => ({ id: r.id, name: r.name ?? "" }))}
        />
      </div>
    {/if}
  </div>
{/if}
