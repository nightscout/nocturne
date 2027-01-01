<script lang="ts">
  /**
   * The whole range at a glance: one block per profile version, a mark at each change, and the
   * glucose trace. The window drawn on it is the stretch the stage shows; a press or drag on the
   * track moves it.
   */
  import { Chart, Svg, Area, Circle, Spline } from "layerchart";
  import { scaleLinear } from "d3-scale";
  import { curveLinear } from "d3";
  import type { GlucoseTrace, ProfileChange, ProfileVersion } from "#lib/api/index.js";
  import {
    dotScale,
    glucoseAxisMax,
    highestGlucose,
    isDrawn,
    loneRunPoints,
    withRunBreaks,
  } from "@nocturne/charts/core";
  import { Button } from "#lib/components/ui/button/index.js";
  import { formatDateTimeCompact, formatShortDate } from "#lib/utils/formatting.js";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import GapNote from "./GapNote.svelte";
  import { fractionOf, isSwitch, versionLabel } from "./timeline-format.js";
  import { DOT_RADIUS, tracePoints, type TracePoint } from "./trace-runs.js";

  interface Props {
    range: [number, number];
    versions: ProfileVersion[];
    changes: ProfileChange[];
    glucose: GlucoseTrace | null;
    /** The stage's window, or null when the stage does not draw one. */
    window: [number, number] | null;
    selectedChange: number | null;
    onWindowMove?: (start: number) => void;
    onSelectChange?: (mills: number) => void;
  }

  let {
    range,
    versions,
    changes,
    glucose,
    window: stageWindow,
    selectedChange,
    onWindowMove,
    onSelectChange,
  }: Props = $props();

  const TONES = [
    "var(--chart-1)",
    "var(--chart-2)",
    "var(--chart-3)",
    "var(--chart-4)",
    "var(--chart-5)",
  ];

  /** One tone per profile name, so a profile that comes back reads as the same one. */
  const toneOf = $derived.by(() => {
    const names = [...new Set(versions.map((v) => v.profileName ?? ""))];
    return (name: string | undefined) => TONES[names.indexOf(name ?? "") % TONES.length];
  });

  const trace = $derived(tracePoints(glucose?.points ?? null));
  const drawnTrace = $derived(withRunBreaks(trace));
  let trackWidth = $state(0);
  const loneBuckets = $derived(
    loneRunPoints(trace, (p) => p.v, dotScale(range[0], range[1], trackWidth, DOT_RADIUS))
  );

  const glucoseYMax = $derived(glucoseAxisMax(highestGlucose(trace.map((p) => p.high))));

  let track = $state<HTMLDivElement | null>(null);
  let dragStart = $state<number | null>(null);

  const windowLength = $derived(stageWindow ? stageWindow[1] - stageWindow[0] : 0);
  const shownStart = $derived(dragStart ?? stageWindow?.[0] ?? null);

  function startAt(clientX: number): number {
    const box = track!.getBoundingClientRect();
    const at = range[0] + ((clientX - box.left) / box.width) * (range[1] - range[0]);
    return Math.round(Math.min(range[1] - windowLength, Math.max(range[0], at - windowLength / 2)));
  }

  function onPointerDown(event: PointerEvent) {
    if (!stageWindow || !track || event.button !== 0) return;
    track.setPointerCapture(event.pointerId);
    dragStart = startAt(event.clientX);
  }

  function onPointerMove(event: PointerEvent) {
    if (dragStart === null) return;
    dragStart = startAt(event.clientX);
  }

  function onPointerUp() {
    if (dragStart === null) return;
    onWindowMove?.(dragStart);
    dragStart = null;
  }

  const ticks = $derived.by(() => {
    const count = 6;
    return Array.from(
      { length: count + 1 },
      (_, i) => range[0] + ((range[1] - range[0]) * i) / count
    );
  });
</script>

<div class="space-y-1">
  <!-- Change marks sit above the track so each stays a button of its own. -->
  <div class="relative h-5 {changes.length === 0 ? 'hidden' : ''}">
    {#each changes as change (change.mills)}
      {@const selected = selectedChange === change.mills}
      <span
        class="absolute top-0 left-(--mark-left) -translate-x-1/2"
        style:--mark-left="{fractionOf(change.mills ?? 0, range[0], range[1]) * 100}%"
      >
        <Button
          variant="ghost"
          size="icon-2xs"
          aria-label="{isSwitch(change)
            ? 'Profile switch'
            : 'Profile edit'}, {formatDateTimeCompact(change.mills ?? 0, reportTimeZone())}"
          aria-pressed={selected}
          onclick={() => onSelectChange?.(change.mills ?? 0)}
        >
          <span
            class="block size-2 rotate-45 border {selected
              ? 'scale-150 border-foreground bg-foreground forced-colors:bg-system-text'
              : isSwitch(change)
                ? 'border-foreground bg-foreground/70 forced-colors:bg-system-text'
                : 'border-foreground bg-card'}"
          ></span>
        </Button>
      </span>
    {/each}
  </div>

  <div
    bind:this={track}
    bind:clientWidth={trackWidth}
    class="relative touch-none select-none {stageWindow
      ? 'cursor-grab active:cursor-grabbing'
      : ''}"
    role="presentation"
    onpointerdown={onPointerDown}
    onpointermove={onPointerMove}
    onpointerup={onPointerUp}
    onpointercancel={onPointerUp}
  >
    <div class="relative h-7 overflow-hidden rounded-sm bg-muted/40">
      {#each versions as version (version.startMills)}
        {@const left = fractionOf(version.startMills ?? 0, range[0], range[1])}
        {@const right = fractionOf(version.endMills ?? 0, range[0], range[1])}
        <div
          class="absolute inset-y-0 overflow-hidden border-l border-background bg-(--tone)/30 color-key forced-colors:border-system-text forced-colors:text-system-text px-1.5 text-2xs leading-7 font-medium whitespace-nowrap left-(--block-left) w-(--block-width)"
          style:--tone={toneOf(version.profileName)}
          style:--block-left="{left * 100}%"
          style:--block-width="{(right - left) * 100}%"
          title="{versionLabel(version)}, {formatDateTimeCompact(
            version.startMills ?? 0,
            reportTimeZone()
          )} – {formatDateTimeCompact(version.endMills ?? 0, reportTimeZone())}"
        >
          {versionLabel(version)}
        </div>
      {/each}
    </div>

    {#if trace.length > 0 && glucoseYMax !== null}
      <div class="h-12">
        <Chart
          data={[]}
          xScale={scaleLinear()}
          xDomain={range}
          yScale={scaleLinear()}
          yDomain={[0, glucoseYMax]}
          padding={{ top: 4, bottom: 2, left: 0, right: 0 }}
        >
          <Svg>
            <Area
              data={drawnTrace}
              x={(d: TracePoint) => d.t}
              defined={isDrawn}
              y0={(d: TracePoint) => d.low}
              y1={(d: TracePoint) => d.high}
              curve={curveLinear}
              class="fill-glucose-in-range/20"
            />
            <Spline
              data={drawnTrace}
              x={(d: TracePoint) => d.t}
              defined={isDrawn}
              y={(d: TracePoint) => d.v}
              curve={curveLinear}
              class="fill-none stroke-glucose-in-range stroke-1"
            />
            {#if loneBuckets.length > 0}
              <Circle
                data={loneBuckets}
                key={(d: TracePoint) => d.t}
                cx={(d: TracePoint) => d.t}
                cy={(d: TracePoint) => d.v}
                r={DOT_RADIUS}
                class="fill-glucose-in-range"
              />
            {/if}
          </Svg>
        </Chart>
      </div>
    {/if}

    {#if shownStart !== null}
      <div
        class="pointer-events-none absolute inset-y-0 rounded-sm border border-foreground bg-foreground/8 left-(--window-left) w-(--window-width)"
        style:--window-left="{fractionOf(shownStart, range[0], range[1]) * 100}%"
        style:--window-width="{(windowLength / (range[1] - range[0])) * 100}%"
      ></div>
    {/if}
  </div>

  <div class="relative h-4 text-2xs text-muted-foreground tabular-nums" aria-hidden="true">
    {#each ticks as tick, i (tick)}
      <span
        class="absolute left-(--tick-left) whitespace-nowrap {i % 2 === 1
          ? 'max-sm:hidden'
          : ''} {i === 0 ? '' : i === ticks.length - 1 ? '-translate-x-full' : '-translate-x-1/2'}"
        style:--tick-left="{(i / (ticks.length - 1)) * 100}%"
      >
        {formatShortDate(tick, false, reportTimeZone())}
      </span>
    {/each}
  </div>

  <GapNote {glucose} drawing="strip" />
</div>
