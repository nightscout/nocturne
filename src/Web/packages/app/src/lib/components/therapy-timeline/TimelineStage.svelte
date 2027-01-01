<script lang="ts">
  /**
   * The stage of the therapy timeline: each schedule in real time with what was in effect over it,
   * the glucose under them, and the pump, life and device lanes, all on one time axis. Change marks
   * run through every lane.
   */
  import { estimated, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
  import {
    ProfileAttribute,
    type StateSpanCategory,
    type BasalDeliverySpanDto,
    type DeviceRenewalEvent,
    type GlucoseTrace,
    type ProfileChange,
    type ProfileLaneStep,
    type ProfileLanes,
  } from "#lib/api/index.js";
  import { stateSpanCategoryLabel } from "#lib/components/alerts/alert-labels.svelte.js";
  import { chartSpanStateLabel } from "#lib/components/dashboard/glucose-chart/chart-labels.svelte.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { getRenewalLabel } from "#lib/constants/device-event-types.svelte.js";
  import { renewalIcons } from "@nocturne/charts/icons";
  import {
    bgLabel,
    formatDateTimeCompact,
    formatMediumDateTime,
    formatShortDate,
    hourLabel,
    bgText,
  } from "#lib/utils/formatting.js";
  import {
    dotScale,
    drawnBasal,
    glucoseAxisMax,
    highestGlucose,
    loneRunPoints,
    withRunBreaks,
    type GlucoseThresholds,
    type RunPoint,
    type AxisTick,
    zonedTicks,
  } from "@nocturne/charts/core";
  import { reportTimeZone } from "#lib/reports/report-day.js";
  import TimelineLane, { type LaneBandPoint, type LanePoint } from "./TimelineLane.svelte";
  import SpanLane from "./SpanLane.svelte";
  import GapNote from "./GapNote.svelte";
  import { closeRoundedEnds, stepRuns } from "./step-runs.js";
  import { DOT_RADIUS, drawnPointAt, nearestDot, tracePoints } from "./trace-runs.js";
  import {
    DAY_MS,
    attributeUnit,
    attributeValue,
    fractionOf,
    isSwitch,
  } from "./timeline-format.js";

  interface StageSpan {
    id: string;
    state: string;
    category?: StateSpanCategory;
    startMills: number;
    endMills: number;
    color: string;
  }

  export type LaneGroup = "profile" | "glucose" | "pump" | "life" | "devices";

  interface Props {
    window: [number, number];
    lanes: ProfileLanes | null;
    glucose: GlucoseTrace | null;
    basalDelivery: BasalDeliverySpanDto[] | null;
    pumpModes: StageSpan[] | null;
    overrides: StageSpan[] | null;
    activities: StageSpan[] | null;
    sleep: StageSpan[] | null;
    deviceEvents: Required<Pick<DeviceRenewalEvent, "id" | "mills" | "renewal">>[] | null;
    changes: ProfileChange[];
    selectedChange: number | null;
    hidden: ReadonlySet<LaneGroup>;
    /** Null while they are not known: the glucose lane then draws no range and one neutral colour. */
    thresholds: GlucoseThresholds | null;
    onSelectChange?: (mills: number) => void;
  }

  let {
    window: stageWindow,
    lanes,
    glucose,
    basalDelivery,
    pumpModes,
    overrides,
    activities,
    sleep,
    deviceEvents,
    changes,
    selectedChange,
    hidden,
    thresholds,
    onSelectChange,
  }: Props = $props();

  const from = $derived(stageWindow[0]);
  const to = $derived(stageWindow[1]);

  function timed(steps: ProfileLaneStep[] | undefined) {
    return (steps ?? []).map((s) => ({
      startMills: s.startMills ?? 0,
      endMills: s.endMills ?? to,
      low: s.value ?? 0,
      high: s.high ?? s.value ?? 0,
    }));
  }

  function stepPoints(steps: ProfileLaneStep[] | undefined): LanePoint[] {
    return stepRuns(timed(steps), (s) => ({ v: s.low }));
  }

  function bandPoints(steps: ProfileLaneStep[] | undefined): LaneBandPoint[] {
    return stepRuns(timed(steps), (s) => ({ low: s.low, high: s.high }));
  }

  function domain(values: number[], floorAtZero: boolean): [number, number] {
    if (values.length === 0) return [0, 1];
    const max = Math.max(...values);
    const min = floorAtZero ? 0 : Math.min(...values);
    const pad = (max - min || max || 1) * 0.15;
    return [floorAtZero ? 0 : Math.max(0, min - pad), max + pad];
  }

  /** The delivery with a known rate, as the lane draws it and the readout reads it. */
  const deliverySpans = $derived(
    closeRoundedEnds(
      (basalDelivery ?? [])
        .map(drawnBasal)
        .flatMap((s) =>
          s.rate == null
            ? []
            : [
                {
                  startMills: Math.max(s.startMills ?? 0, from),
                  endMills: Math.min(s.endMills ?? to, to),
                  rate: s.rate,
                },
              ]
        )
        .filter((s) => s.endMills > s.startMills)
        .sort((a, b) => a.startMills - b.startMills)
    )
  );
  const delivered = $derived(stepRuns(deliverySpans, (s) => ({ v: s.rate })));

  const basalScheduled = $derived(stepPoints(lanes?.basal));
  const basalDomain = $derived(
    domain(
      [...basalScheduled, ...delivered].map((p) => p.v),
      true
    )
  );

  const sensitivityScheduled = $derived(stepPoints(lanes?.sensitivity));
  const sensitivityLoop = $derived(
    (lanes?.loop ?? []).map((p) => ({
      t: p.mills ?? 0,
      time: new Date(p.mills ?? 0),
      v: p.sensitivity ?? 0,
      startsRun: p.startsRun,
    }))
  );
  const sensitivityLine = $derived(withRunBreaks(sensitivityLoop));
  const sensitivityDomain = $derived(
    domain(
      [...sensitivityScheduled, ...sensitivityLoop].map((p) => p.v),
      false
    )
  );

  const carbRatioScheduled = $derived(stepPoints(lanes?.carbRatio));
  const carbRatioDomain = $derived(
    domain(
      carbRatioScheduled.map((p) => p.v),
      false
    )
  );

  const targetBand = $derived(bandPoints(lanes?.targets));
  const temporaryTargets = $derived(
    (lanes?.temporaryTargets ?? []).map((s, i) => ({
      key: `temporary-${s.startMills}-${i}`,
      points: bandPoints([s]),
    }))
  );
  const targetDomain = $derived(
    domain(
      [...targetBand, ...temporaryTargets.flatMap((t) => t.points)].flatMap((p) => [p.low, p.high]),
      false
    )
  );

  const trace = $derived(tracePoints(glucose?.points ?? null));
  const traceLine = $derived(withRunBreaks(trace));

  let plotWidth = $state(0);
  const dots = $derived(dotScale(from, to, plotWidth, DOT_RADIUS));
  const sensitivityDots = $derived(loneRunPoints(sensitivityLoop, (p) => p.v, dots));
  const traceDots = $derived(loneRunPoints(trace, (p) => p.v, dots));

  const glucoseMax = $derived(glucoseAxisMax(highestGlucose(trace.map((p) => p.high))));

  const hasProfile = $derived(
    basalScheduled.length +
      sensitivityScheduled.length +
      carbRatioScheduled.length +
      targetBand.length >
      0
  );

  const visibleChanges = $derived(
    changes.filter((c) => (c.mills ?? 0) > from && (c.mills ?? 0) < to)
  );

  const zone = $derived(reportTimeZone());
  const ticks = $derived(zonedTicks([from, to], zone, 7));

  function tickLabel(tick: AxisTick): string {
    return tick.midnight ? formatShortDate(tick.mills, false, zone) : hourLabel(tick.mills, zone);
  }

  const worded = (spans: StageSpan[], label: (span: StageSpan) => string) =>
    spans.map((span) => ({ ...span, label: label(span) }));

  /** An activity's own words, unless they only repeat its category or it has none. */
  function activityLabel({ state, category }: StageSpan): string {
    return category && (!state || state.toLowerCase() === category.toLowerCase())
      ? stateSpanCategoryLabel(category)
      : chartSpanStateLabel(state);
  }

  const deviceMarkers = $derived(
    (deviceEvents ?? []).map((e) => ({
      id: e.id,
      mills: e.mills,
      title: getRenewalLabel(e.renewal),
    }))
  );
  const iconOf = $derived(
    new Map((deviceEvents ?? []).map((e) => [e.id, renewalIcons[e.renewal]]))
  );

  /** How far from a dot a finger still takes it, in pixels: half a comfortable touch target. */
  const FINGER_REACH = 22;

  /** How far a finger may move between touching and lifting for it to be a tap, in pixels. */
  const TAP_SLOP = 10;

  let plot = $state<HTMLDivElement | null>(null);
  let pointedAt = $state<number | null>(null);
  // A tapped time outlives a move of the window, so it can lie outside the one now drawn.
  const readingAt = $derived(
    pointedAt !== null && pointedAt >= from && pointedAt <= to ? pointedAt : null
  );
  /** How far from a dot's middle the pointer is still on it. */
  const dotReachMs = $derived(dots.radius * dots.msPerPixel);

  /** The time under the pointer, or null off the plot. */
  function timeUnder(event: PointerEvent, box: DOMRect): number | null {
    const at = from + ((event.clientX - box.left) / box.width) * (to - from);
    return at >= from && at <= to ? at : null;
  }

  /** Whether the pointer reads by pressing: a finger, or a pen, which can also hover. */
  const taps = (event: PointerEvent) =>
    event.pointerType === "touch" || event.pointerType === "pen";

  function onPointerMove(event: PointerEvent) {
    const hovering = event.pointerType !== "touch" && !(taps(event) && event.buttons > 0);
    if (!plot || !hovering) return;
    pointedAt = timeUnder(event, plot.getBoundingClientRect());
  }

  let readoutBox = $state<HTMLDivElement | null>(null);
  let pressed: { x: number; y: number } | null = null;

  function onPointerDown(event: PointerEvent) {
    pressed = { x: event.clientX, y: event.clientY };
  }

  /**
   * A tap, which stays until the next one. A swipe is none: one that scrolls the page ends in no
   * pointerup, and one at the end of the page lifts away from where it began.
   */
  function onPointerUp(event: PointerEvent) {
    if (!plot || !pressed || !taps(event)) return;
    if (event.target instanceof Node && readoutBox?.contains(event.target)) return;
    if (Math.hypot(event.clientX - pressed.x, event.clientY - pressed.y) > TAP_SLOP) return;
    const at = timeUnder(event, plot.getBoundingClientRect());
    const dot =
      at === null ? null : nearestDot(dotsUnder(event), at, FINGER_REACH * dots.msPerPixel);
    pointedAt = dot?.time.getTime() ?? at;
  }

  function onPointerLeave(event: PointerEvent) {
    if (!taps(event)) pointedAt = null;
  }

  /** The points drawn as dots in the lane under the pointer. */
  function dotsUnder({ target }: PointerEvent): RunPoint[] {
    const lane = target instanceof Element && target.closest<HTMLElement>("[data-lane]");
    switch (lane && lane.dataset.lane) {
      case "sensitivity":
        return sensitivityDots;
      case "glucose":
        return traceDots;
      default:
        return [];
    }
  }

  function stepAt(steps: ProfileLaneStep[] | undefined, at: number): ProfileLaneStep | undefined {
    return (steps ?? []).find((s) => (s.startMills ?? 0) <= at && at < (s.endMills ?? 0));
  }

  interface ReadoutSlot {
    key: "basal" | "sensitivity" | "carbRatio" | "target" | "glucose";
    label: string;
    value: string | null;
    detail: string | null;
  }

  /**
   * The slots of the readout, one per value lane on screen. Which slots there are follows the lanes
   * shown, never the pointer, so a slot holds its place while the values under it change.
   */
  const readoutKeys = $derived.by(() => {
    const keys: ReadoutSlot["key"][] = [];
    if (!hidden.has("profile") && lanes !== null && hasProfile)
      keys.push("basal", "sensitivity", "carbRatio", "target");
    if (!hidden.has("glucose") && glucose !== null) keys.push("glucose");
    return keys;
  });

  /** The readings of the lanes at the pointer, as the lanes draw them. */
  function readoutAt(at: number): ReadoutSlot[] {
    return readoutKeys.map((key): ReadoutSlot => {
      switch (key) {
        case "basal": {
          const basal = stepAt(lanes?.basal, at);
          const delivery = deliverySpans.find((s) => s.startMills <= at && at < s.endMills);
          return {
            key,
            label: "Basal",
            value: basal ? `${attributeValue(ProfileAttribute.Basal, basal.value)} U/h` : null,
            detail: delivery ? `${delivery.rate.toFixed(2)} U/h delivered` : null,
          };
        }
        case "sensitivity": {
          const sensitivity = stepAt(lanes?.sensitivity, at);
          const loop = drawnPointAt(sensitivityLoop, sensitivityDots, at, dotReachMs);
          const unit = attributeUnit(ProfileAttribute.Sensitivity);
          return {
            key,
            label: "Sensitivity",
            value: sensitivity
              ? `${attributeValue(ProfileAttribute.Sensitivity, sensitivity.value)} ${unit}`
              : null,
            detail: loop ? `${bgText(loop.v)} ${unit} from the loop` : null,
          };
        }
        case "carbRatio": {
          const carbRatio = stepAt(lanes?.carbRatio, at);
          return {
            key,
            label: "Carb ratio",
            value: carbRatio ? attributeValue(ProfileAttribute.CarbRatio, carbRatio.value) : null,
            detail: null,
          };
        }
        case "target": {
          const temporary = stepAt(lanes?.temporaryTargets, at);
          const target = temporary ?? stepAt(lanes?.targets, at);
          return {
            key,
            label: "Target",
            value: target
              ? `${attributeValue(ProfileAttribute.TargetRange, target.value, target.high)} ${bgLabel()}`
              : null,
            detail: temporary ? "Temporary target" : null,
          };
        }
        case "glucose": {
          const average = drawnPointAt(trace, traceDots, at, dotReachMs);
          return {
            key,
            label: "Glucose",
            value: average
              ? average.side
                ? shownGlucose(average.v, average.side)
                : `${estimated(bgText(average.v), average.isEstimate)} ${bgLabel()}`
              : null,
            detail: null,
          };
        }
      }
    });
  }

  const readout = $derived(readingAt === null ? null : readoutAt(readingAt));
</script>

<div
  class="relative [--tl-axis:2.75rem] [--tl-label:5rem] @2xl:[--tl-label:6.5rem]"
  role="group"
  aria-label="Therapy timeline lanes"
  onpointermove={onPointerMove}
  onpointerdown={onPointerDown}
  onpointerup={onPointerUp}
  onpointerleave={onPointerLeave}
>
  <!-- Every slot is three single lines in a column whose width follows the stage, never the
       values, so neither the lanes nor the slots move while the pointer reads across them. -->
  <div
    bind:this={readoutBox}
    class="relative pb-2 text-xs"
    aria-live="off"
    data-testid="timeline-readout"
  >
    <dl class="grid grid-cols-[repeat(auto-fill,minmax(11rem,1fr))] gap-x-4 gap-y-1 tabular-nums">
      <div class="min-w-0">
        <dt class="h-4 truncate leading-4 text-muted-foreground">
          {#if readout}Time{/if}
        </dt>
        <dd class="h-4 truncate leading-4 font-medium">
          {readingAt === null ? "" : formatMediumDateTime(readingAt, zone)}
        </dd>
      </div>
      {#each readoutKeys as key, i (key)}
        {@const slot = readout?.[i]}
        <div class="min-w-0">
          <dt class="h-4 truncate leading-4 text-muted-foreground">{slot?.label ?? ""}</dt>
          <dd class="h-4 truncate leading-4" title={slot?.value ?? undefined}>
            {slot ? (slot.value ?? "—") : ""}
          </dd>
          <dd
            class="h-4 truncate leading-4 text-muted-foreground"
            title={slot?.detail ?? undefined}
          >
            {slot?.detail ?? ""}
          </dd>
        </div>
      {/each}
    </dl>
    {#if readingAt === null}
      <p class="absolute inset-x-0 top-0 leading-4 text-muted-foreground">
        Point at the lanes, or select a time in them, to read the values.
      </p>
    {/if}
  </div>

  <div class="relative pt-5">
    {#if !hidden.has("profile")}
      {#if lanes === null}
        <!-- The versions card above says why the profile lanes are absent. -->
      {:else if !hasProfile}
        <p class="border-t border-border py-4 text-sm text-muted-foreground">
          No profile is recorded for this time.
        </p>
      {:else}
        <TimelineLane
          label="Basal"
          unit="U/h"
          xDomain={stageWindow}
          yDomain={basalDomain}
          areas={[
            { key: "delivered", points: delivered, class: "fill-basal/40 stroke-basal stroke-1" },
          ]}
          lines={[
            {
              key: "scheduled",
              points: basalScheduled,
              step: true,
              dash: "4,3",
              class: "stroke-foreground/70 stroke-2",
            },
          ]}
          axisFormat={(v) => v.toFixed(v < 10 ? 1 : 0)}
          heightClass="h-20"
        />
        <TimelineLane
          label="Sensitivity"
          lane="sensitivity"
          unit={attributeUnit(ProfileAttribute.Sensitivity)}
          xDomain={stageWindow}
          yDomain={sensitivityDomain}
          lines={[
            {
              key: "loop",
              points: sensitivityLine,
              dots: { points: sensitivityDots, class: "fill-insulin" },
              class: "stroke-insulin stroke-1",
            },
            {
              key: "scheduled",
              points: sensitivityScheduled,
              step: true,
              dash: "4,3",
              class: "stroke-foreground/70 stroke-2",
            },
          ]}
          axisFormat={(v) => bgText(v)}
        />
        <TimelineLane
          label="Carb ratio"
          unit="g/U"
          xDomain={stageWindow}
          yDomain={carbRatioDomain}
          lines={[
            {
              key: "scheduled",
              points: carbRatioScheduled,
              step: true,
              dash: "4,3",
              class: "stroke-foreground/70 stroke-2",
            },
          ]}
          axisFormat={(v) => v.toFixed(v < 10 ? 1 : 0)}
        />
        <TimelineLane
          label="Target"
          unit={bgLabel()}
          xDomain={stageWindow}
          yDomain={targetDomain}
          bands={[
            {
              key: "scheduled",
              points: targetBand,
              step: true,
              class: "fill-glucose-in-range/25 stroke-glucose-in-range stroke-1",
            },
            ...temporaryTargets.map((t) => ({
              key: t.key,
              points: t.points,
              step: true,
              class: "fill-foreground/30 stroke-foreground stroke-1",
            })),
          ]}
          axisFormat={(v) => bgText(v)}
        />
      {/if}
    {/if}

    {#if !hidden.has("glucose") && glucose !== null}
      {#if trace.length > 0 && glucoseMax !== null}
        <TimelineLane
          label="Glucose"
          lane="glucose"
          unit={bgLabel()}
          xDomain={stageWindow}
          yDomain={[0, glucoseMax]}
          bands={[
            ...(thresholds
              ? [
                  {
                    key: "range",
                    points: [
                      { t: from, low: thresholds.low, high: thresholds.high },
                      { t: to, low: thresholds.low, high: thresholds.high },
                    ],
                    class: "fill-glucose-in-range/10",
                  },
                ]
              : []),
            {
              key: "spread",
              points: traceLine,
              class: thresholds ? "fill-glucose-in-range/25" : "fill-muted-foreground/25",
            },
          ]}
          lines={[
            {
              key: "average",
              points: traceLine,
              dots: {
                points: traceDots,
                class: thresholds ? "fill-glucose-in-range" : "fill-muted-foreground",
              },
              class: thresholds
                ? "stroke-glucose-in-range stroke-2"
                : "stroke-muted-foreground stroke-2",
            },
          ]}
          axisFormat={(v) => bgText(v)}
        />
      {:else if trace.length === 0}
        <p class="border-t border-border py-3 text-sm text-muted-foreground">
          No glucose readings in this time.
        </p>
      {/if}
    {/if}

    {#if !hidden.has("pump")}
      {#if pumpModes !== null}
        <SpanLane
          label="Pump mode"
          xDomain={stageWindow}
          spans={worded(pumpModes, (s) => chartSpanStateLabel(s.state))}
        />
      {/if}
      {#if overrides !== null}
        <SpanLane
          label="Override"
          xDomain={stageWindow}
          spans={worded(overrides, (s) => chartSpanStateLabel(s.state))}
        />
      {/if}
    {/if}

    {#if !hidden.has("life")}
      {#if activities !== null}
        <SpanLane
          label="Activity"
          xDomain={stageWindow}
          spans={worded(activities, activityLabel)}
        />
      {/if}
      {#if sleep !== null}
        <SpanLane label="Sleep" xDomain={stageWindow} spans={worded(sleep, () => "")} />
      {/if}
    {/if}

    {#if !hidden.has("devices") && deviceEvents !== null}
      <SpanLane label="Devices" xDomain={stageWindow} markers={deviceMarkers}>
        {#snippet marker(point)}
          {@const Icon = iconOf.get(point.id)}
          {#if Icon}
            <Icon size={12} />
          {/if}
        {/snippet}
      </SpanLane>
    {/if}

    <!-- The plot column, over every lane: the change marks and the pointer's rule. -->
    <div
      bind:this={plot}
      bind:clientWidth={plotWidth}
      class="pointer-events-none absolute inset-y-0 right-(--tl-axis) left-(--tl-label)"
    >
      {#each visibleChanges as change (change.mills)}
        {@const selected = selectedChange === change.mills}
        <div
          class="absolute inset-y-0 left-(--mark-left) w-px forced-colors:bg-system-text {selected
            ? 'bg-foreground'
            : 'bg-foreground/35'}"
          style:--mark-left="{fractionOf(change.mills ?? 0, from, to) * 100}%"
        >
          <Button
            variant="ghost"
            size="icon-2xs"
            class="pointer-events-auto absolute top-0 left-1/2 -translate-x-1/2"
            aria-label="{isSwitch(change)
              ? 'Profile switch'
              : 'Profile edit'}, {formatDateTimeCompact(change.mills ?? 0, zone)}"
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
        </div>
      {/each}
      {#if readingAt !== null}
        <div
          class="absolute top-5 bottom-0 left-(--hover-left) w-px bg-muted-foreground/60 forced-colors:bg-system-text"
          style:--hover-left="{fractionOf(readingAt, from, to) * 100}%"
        ></div>
      {/if}
    </div>
  </div>

  <div class="grid grid-cols-[var(--tl-label)_minmax(0,1fr)_var(--tl-axis)] border-t border-border">
    <div></div>
    <div class="relative h-5 text-2xs text-muted-foreground tabular-nums" aria-hidden="true">
      {#each ticks as tick (tick.mills)}
        <span
          class="absolute top-1 left-(--tick-left) -translate-x-1/2 whitespace-nowrap {tick.midnight ||
          to - from <= DAY_MS
            ? ''
            : 'max-sm:hidden'}"
          style:--tick-left="{fractionOf(tick.mills, from, to) * 100}%"
        >
          {tickLabel(tick)}
        </span>
      {/each}
    </div>
    <div></div>
  </div>

  <!-- Under the axis and not under its lane, so no lane moves when a window has a note and the next has none. -->
  {#if !hidden.has("glucose")}
    <GapNote {glucose} drawing="lane" />
  {/if}
</div>
