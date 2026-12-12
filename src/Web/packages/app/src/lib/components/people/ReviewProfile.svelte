<!--
  A person's glucose by hour of the day: the 5th to 95th percentile faint, the 25th to 75th stronger and the median as a
  line, each in the colour of the glucose range it lies in, with the target range as two lines. Where the 5th percentile
  or the median is below the range, a marker shows it, so a low does not rest on colour alone. Hatched when the sensor was
  worn too little. `compact` is the row's size, with no axes; `full` adds the axes in the viewer's unit, the values of the
  target range, the name of each percentile at the right edge, and the figures of an hour under the pointer.
-->
<script lang="ts">
  import type { TenantReviewHourlyProfile, TenantReviewThresholds } from "@nocturne/api-client";
  import { curveMonotoneX } from "d3-shape";
  import {
    Area,
    Axis,
    Chart,
    Highlight,
    Points,
    RectClipPath,
    Rule,
    Spline,
    Svg,
    Text,
    Tooltip,
  } from "layerchart";
  import { textureBackground } from "@nocturne/charts/core";
  import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
  import { bgLabel, bgText, bgValue, formatLocale } from "#lib/utils/formatting.js";
  import WhenNear from "./WhenNear.svelte";
  import { hourOfDay, wholePercent } from "./review-format.js";
  import { profileLabel } from "./review-phrases.svelte.js";
  import {
    PERCENTILES_HIGHEST_FIRST,
    PROFILE_Y_DOMAIN,
    asEndOfDay,
    convertedRuns,
    edgeLabels,
    lowMarks,
    profileDomain,
    profileRuns,
    reachedSpans,
    spreadApart,
    zoneSpans,
    type Percentile,
    type ProfilePoint,
    type ProfileZone,
  } from "./review-profile.js";

  interface Props {
    profile: TenantReviewHourlyProfile;
    thresholds: TenantReviewThresholds;
    /** The period has too little data for its figures to stand for it. */
    limited: boolean;
    size?: "compact" | "full";
    class?: string;
  }

  const { profile, thresholds, limited, size = "compact", class: className = "" }: Props = $props();

  const ZONE_CLASS: Record<ProfileZone, { outer: string; inner: string; median: string }> = {
    "very-low": {
      outer: "fill-glucose-very-low/25 dark:fill-glucose-very-low/40",
      inner: "fill-glucose-very-low/55 dark:fill-glucose-very-low/60",
      median: "stroke-glucose-very-low",
    },
    low: {
      outer: "fill-glucose-low/25 dark:fill-glucose-low/40",
      inner: "fill-glucose-low/55 dark:fill-glucose-low/60",
      median: "stroke-glucose-low",
    },
    "in-range": {
      outer: "fill-glucose-in-range/25 dark:fill-glucose-in-range/40",
      inner: "fill-glucose-in-range/55 dark:fill-glucose-in-range/60",
      median: "stroke-glucose-in-range",
    },
    high: {
      outer: "fill-glucose-high/25 dark:fill-glucose-high/40",
      inner: "fill-glucose-high/55 dark:fill-glucose-high/60",
      median: "stroke-glucose-high",
    },
    "very-high": {
      outer: "fill-glucose-very-high/25 dark:fill-glucose-very-high/40",
      inner: "fill-glucose-very-high/55 dark:fill-glucose-very-high/60",
      median: "stroke-glucose-very-high",
    },
    unknown: {
      outer: "fill-foreground/10",
      inner: "fill-foreground/25",
      median: "stroke-foreground",
    },
  };

  const PERCENT_OF: Record<Percentile, number> = { p5: 5, p25: 25, p50: 50, p75: 75, p95: 95 };
  const HOUR_TICKS = [0, 3, 6, 9, 12, 15, 18, 21, 24];
  const PADDING = {
    compact: { top: 2, bottom: 2, left: 0, right: 0 },
    full: { top: 8, bottom: 20, left: 30, right: 30 },
  };
  /** The least distance, in pixels, between two percentile names at the right edge. */
  const EDGE_LABEL_GAP = 11;
  /**
   * A clip reaches this far past the first and the last range, so a line on the edge of the span
   * keeps its width.
   */
  const CLIP_OVERHANG = 4;
  // Drawn over the bands, so each label wears a paper-coloured halo to stay legible where a band crosses it.
  const HALO = "stroke-background [stroke-width:3px] [paint-order:stroke]";

  const full = $derived(size === "full");
  const padding = $derived(PADDING[size]);
  const domain = $derived(full ? profileDomain(profile) : PROFILE_Y_DOMAIN);
  const runs = $derived(convertedRuns(profileRuns(profile, domain), bgValue));
  const yDomain = $derived<[number, number]>([bgValue(domain[0]), bgValue(domain[1])]);
  const edges = $derived({
    veryLow: thresholds.veryLow == null ? undefined : bgValue(thresholds.veryLow),
    low: thresholds.low == null ? undefined : bgValue(thresholds.low),
    high: thresholds.high == null ? undefined : bgValue(thresholds.high),
    veryHigh: thresholds.veryHigh == null ? undefined : bgValue(thresholds.veryHigh),
  });
  const spans = $derived(reachedSpans(zoneSpans(edges, yDomain), runs));
  const marks = $derived(lowMarks(runs, profile));
  const labels = $derived(full ? edgeLabels(runs) : []);
  const hatch = $derived(limited ? textureBackground("limited-data") : null);

  const digits = $derived(glucoseUnits.current === "mmol" ? 1 : 0);

  /** A figure of the chart, which is already in the viewer's unit, as a threshold is written. */
  function figure(value: number): string {
    return value.toLocaleString(formatLocale(), {
      minimumFractionDigits: digits,
      maximumFractionDigits: digits,
    });
  }

  /** An hour of the axis, which ends at 24: midnight again, named as the end of the day. */
  function dayHour(hour: number): string {
    return hour === 24 ? asEndOfDay(hourOfDay(0)) : hourOfDay(hour);
  }

  /**
   * The figure the API states for a percentile at an hour, which the drawn point may hold at the
   * edge of the span.
   */
  function stated(percentile: Percentile, hour: number): string {
    const mgdl = profile[percentile]?.[hour % 24];
    return mgdl == null ? "" : bgText(mgdl);
  }
</script>

{#if runs.length > 0}
  <div
    role="img"
    aria-label={profileLabel(profile.lowestMedianHour, profile.highestP95Hour, limited)}
    class="relative {className}"
    data-testid={full ? "profile-chart" : "review-profile"}
    data-size={size}
    data-limited={limited ? "" : undefined}
  >
    <WhenNear class="size-full">
      <Chart
        data={runs.flat()}
        x={(point: ProfilePoint) => point.hour}
        y={(point: ProfilePoint) => point.p50}
        xDomain={[0, 24]}
        {yDomain}
        {padding}
        tooltipContext={full ? { mode: "bisect-x" } : false}
      >
        {#snippet children({ context })}
          <Svg>
            {#if full}
              <Axis
                placement="left"
                ticks={4}
                format={(value: number) => figure(value)}
                rule={false}
                grid={{ class: "stroke-border/60" }}
                tickLabelProps={{ class: "text-2xs fill-muted-foreground" }}
              />
              <Axis
                placement="bottom"
                ticks={HOUR_TICKS}
                format={(hour: number) => dayHour(hour)}
                rule={{ class: "stroke-border" }}
                tickOcclusion={{ priority: "start-end" }}
                tickLabelProps={{ class: "text-2xs fill-muted-foreground" }}
              />
            {/if}
            {#each spans as span, index (span.zone)}
              {@const top = index === spans.length - 1 ? -CLIP_OVERHANG : context.yScale(span.to)}
              {@const bottom =
                index === 0 ? context.height + CLIP_OVERHANG : context.yScale(span.from)}
              {@const zone = ZONE_CLASS[span.zone]}
              <RectClipPath x={0} y={top} width={context.width} height={Math.max(bottom - top, 0)}>
                <g data-zone={span.zone}>
                  {#each runs as run, i (i)}
                    <Area
                      data={run}
                      x="hour"
                      y0="p5"
                      y1="p95"
                      curve={curveMonotoneX}
                      class={zone.outer}
                    />
                    <Area
                      data={run}
                      x="hour"
                      y0="p25"
                      y1="p75"
                      curve={curveMonotoneX}
                      class={zone.inner}
                    />
                    <Spline
                      data={run}
                      x="hour"
                      y="p50"
                      curve={curveMonotoneX}
                      class="fill-none {zone.median}"
                      stroke-width={full ? 2 : 1.5}
                    />
                  {/each}
                </g>
              </RectClipPath>
            {/each}
            {#each [edges.low, edges.high] as edge, i (i)}
              {#if edge != null}
                <Rule
                  y={edge}
                  class={full ? "stroke-foreground/60" : "stroke-border"}
                  stroke-width={1}
                />
                {#if full}
                  <Text
                    value={figure(edge)}
                    x={4}
                    y={context.yScale(edge) - 3}
                    verticalAnchor="end"
                    class="text-2xs fill-foreground tabular-nums {HALO}"
                    data-testid="review-profile-edge"
                  />
                {/if}
              {/if}
            {/each}
            {#if marks.length > 0}
              <Points
                data={marks}
                x="hour"
                y="value"
                r={full ? 3 : 2}
                class="fill-glucose-low stroke-background"
                stroke-width={full ? 1 : 0.75}
              />
            {/if}
            {#if full}
              {@const places = spreadApart(
                labels.map((label) => context.yScale(label.value)),
                EDGE_LABEL_GAP,
                0,
                context.height
              )}
              {#each labels as label, i (label.percentile)}
                <Text
                  value={wholePercent(PERCENT_OF[label.percentile])}
                  x={context.width + 4}
                  y={places[i]}
                  verticalAnchor="middle"
                  class="text-2xs fill-muted-foreground tabular-nums"
                  data-testid="review-profile-percentile"
                />
              {/each}
              <Highlight lines={{ class: "stroke-foreground/40" }} />
            {/if}
          </Svg>
          {#if full}
            <Tooltip.Root {context}>
              {#snippet children({ data })}
                {@const point: ProfilePoint = data}
                <Tooltip.Header value={`${dayHour(point.hour)} · ${bgLabel()}`} />
                <Tooltip.List>
                  {#each PERCENTILES_HIGHEST_FIRST as percentile (percentile)}
                    <Tooltip.Item
                      label={wholePercent(PERCENT_OF[percentile])}
                      value={stated(percentile, point.hour)}
                      valueAlign="right"
                    />
                  {/each}
                </Tooltip.List>
              {/snippet}
            </Tooltip.Root>
          {/if}
        {/snippet}
      </Chart>
    </WhenNear>
    {#if hatch}
      <div
        aria-hidden="true"
        class={[
          "pointer-events-none absolute inset-(--plot-inset) bg-(image:--hatch) bg-size-(--hatch-size)",
          full && "opacity-40 dark:invert",
        ]}
        style:--plot-inset="{padding.top}px {padding.right}px {padding.bottom}px {padding.left}px"
        style:--hatch={hatch.image}
        style:--hatch-size={hatch.size}
      ></div>
    {/if}
  </div>
{/if}
