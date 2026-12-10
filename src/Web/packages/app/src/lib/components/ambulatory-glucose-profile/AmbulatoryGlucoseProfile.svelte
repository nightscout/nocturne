<script lang="ts">
  import { tenantChartThresholds } from "#lib/stores/realtime-store.svelte.js";
  import { AreaChart, Tooltip } from "layerchart";
  import { curveStepAfter } from "d3-shape";
  import { EmptyState } from "#lib/components/shared/index.js";
  import {
    glucoseUnits,
    timeFormat,
  } from "#lib/stores/appearance-store.svelte.js";
  import {
    convertToDisplayUnits,
    bgText,
    bgLabel,
    bgRange,
    formatLocale,
  } from "#lib/utils/formatting.js";
  import { CHART_TEXTURES, patternClass } from "@nocturne/charts/core";
  import ChartKey from "#lib/components/charts/print/ChartKey.svelte";
  import { GLUCOSE_BANDS } from "@nocturne/charts/core";
  import type {
    AveragedStats,
    GlycemicThresholds,
    PersonalTargetStep,
  } from "#lib/api/index.js";
  import {
    formatHour as _formatHour,
    transformStats,
    type AgpDataPoint,
  } from "./agp-utils";

  let {
    averagedStats,
    thresholds,
    personalTarget,
  }: {
    averagedStats?: AveragedStats[];
    thresholds?: GlycemicThresholds;
    personalTarget?: PersonalTargetStep[];
  } = $props();

  // Use props directly - parent should provide pre-fetched stats
  const rawData = $derived(averagedStats ?? []);

  // Reactive unit-aware data transformation
  const units = $derived(glucoseUnits.current);
  const isMMOL = $derived(units === "mmol");

  const data = $derived(transformStats(rawData, units));

  // Midnight repeated at 24 so the profile spans the whole day instead of stopping at 11pm.
  const dayData = $derived.by(() => {
    const midnight = data.find((d) => d.hour === 0);
    return midnight ? [...data, { ...midnight, hour: 24 }] : data;
  });

  const HOUR_TICKS = [0, 3, 6, 9, 12, 15, 18, 21, 24];

  const tenantThresholds = tenantChartThresholds();

  // Dynamic Y-axis domain based on units
  const glucoseYMax = $derived(tenantThresholds.current.glucoseYMax);
  const yDomain = $derived<[number, number] | null>(
    glucoseYMax === null
      ? null
      : [0, convertToDisplayUnits(glucoseYMax, units)],
  );

  const targetRange = $derived(
    thresholds?.targetBottom != null && thresholds.targetTop != null
      ? { low: thresholds.targetBottom, high: thresholds.targetTop }
      : null
  );

  type PersonalPoint = { hour: number; low?: number; high?: number };

  const SECONDS_PER_HOUR = 3600;

  // Each step starts at its time of day and the last runs to the day's end.
  const personalData = $derived.by<PersonalPoint[]>(() => {
    const steps = [...(personalTarget ?? [])].sort(
      (a, b) => (a.startSeconds ?? 0) - (b.startSeconds ?? 0)
    );
    const points = steps.map((step) => ({
      hour: (step.startSeconds ?? 0) / SECONDS_PER_HOUR,
      low:
        step.low == null ? undefined : convertToDisplayUnits(step.low, units),
      high:
        step.high == null ? undefined : convertToDisplayUnits(step.high, units),
    }));
    const last = points.at(-1);
    return last ? [...points, { ...last, hour: 24 }] : [];
  });
  const hasPersonal = $derived(personalData.length > 0);

  const personalAt = (hour: number) =>
    personalData.findLast((point) => point.hour <= hour);

  // Time format for X-axis labels
  const is24Hour = $derived(timeFormat.current === "24");
  const formatHour = $derived((hour: number) => _formatHour(hour, is24Hour));

  // Format an already-unit-converted glucose value for the tooltip
  const formatValue = $derived((v?: number | null) =>
    v == null
      ? "–"
      : v.toLocaleString(formatLocale(), {
          minimumFractionDigits: isMMOL ? 1 : 0,
          maximumFractionDigits: isMMOL ? 1 : 0,
        })
  );

  const {
    outer: BAND_OUTER,
    inner: BAND_INNER,
    median: MEDIAN_COLOR,
  } = GLUCOSE_BANDS;

  const { color: PERSONAL_COLOR, dash: PERSONAL_DASH } =
    CHART_TEXTURES["glucose-target"];

  const personalSeries = (
    key: "personalLow" | "personalHigh",
    label: string
  ) => {
    const value = (d: AgpDataPoint) => {
      // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- see data below: the row is one of the series' own steps
      const point = d as unknown as PersonalPoint;
      return key === "personalLow" ? point.low : point.high;
    };
    return {
      key,
      // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- the chart types every series by one row shape; this one carries its own steps
      data: personalData as unknown as AgpDataPoint[],
      value: [value, value],
      color: PERSONAL_COLOR,
      label,
      props: {
        curve: curveStepAfter,
        line: {
          strokeWidth: 1.5,
          "stroke-dasharray": PERSONAL_DASH,
        },
      },
    };
  };

  // Drawn over the bands, so each label wears a paper-coloured halo to stay legible where a band crosses it.
  const RULE_LABEL_CLASS =
    "text-xs fill-foreground stroke-background [stroke-width:3px] [paint-order:stroke]";
</script>

{#if rawData.length > 0 && yDomain}
  <div class="flex h-full w-full flex-col">
    <div class="min-h-0 flex-1">
      <AreaChart
        data={dayData}
        x={(d) => d.hour}
        y={(d) => d.median}
        series={[
          {
            key: "p10",
            value: [
              (d: AgpDataPoint) => d.percentiles?.p25,
              (d: AgpDataPoint) => d.percentiles?.p10,
            ],
            color: BAND_OUTER,
            label: "P10",
            props: { class: patternClass("percentile-outer") },
          },
          {
            key: "p25",
            value: [
              (d: AgpDataPoint) => d.median,
              (d: AgpDataPoint) => d.percentiles?.p25,
            ],
            color: BAND_INNER,
            label: "P25",
            props: { class: patternClass("percentile-inner") },
          },
          {
            key: "median",
            value: [
              (d: AgpDataPoint) => d.median,
              (d: AgpDataPoint) => d.median,
            ],
            color: MEDIAN_COLOR,
            props: {
              line: { strokeWidth: 2.5 },
            },
            label: "Median",
          },
          {
            key: "percentiles.p75",
            value: [
              (d: AgpDataPoint) => d.median,
              (d: AgpDataPoint) => d.percentiles?.p75,
            ],
            color: BAND_INNER,
            label: "P75",
            props: { class: patternClass("percentile-inner") },
          },
          {
            key: "p90",
            value: [
              (d: AgpDataPoint) => d.percentiles?.p75,
              (d: AgpDataPoint) => d.percentiles?.p90,
            ],
            color: BAND_OUTER,
            label: "P90",
            props: { class: patternClass("percentile-outer") },
          },
          ...(hasPersonal
            ? [
                personalSeries("personalLow", "Personal low"),
                personalSeries("personalHigh", "Personal high"),
              ]
            : []),
        ]}
        xDomain={[0, 24]}
        {yDomain}
        seriesLayout="overlap"
        annotations={[
          ...(targetRange
            ? [
                {
                  type: "range" as const,
                  layer: "below" as const,
                  y: [
                    convertToDisplayUnits(targetRange.low, units),
                    convertToDisplayUnits(targetRange.high, units),
                  ],
                  fill: CHART_TEXTURES["target-band"].color,
                  class: patternClass("target-band"),
                },
                {
                  type: "line" as const,
                  layer: "above" as const,
                  y: convertToDisplayUnits(targetRange.low, units),
                  label: `Low ${bgText(targetRange.low)}`,
                  labelPlacement: "bottom-left" as const,
                  labelXOffset: 4,
                  labelYOffset: 4,
                  props: {
                    label: { class: RULE_LABEL_CLASS },
                    line: {
                      class: "stroke-foreground",
                      strokeWidth: 1,
                      "stroke-dasharray": "5 3",
                    },
                  },
                },
                {
                  type: "line" as const,
                  layer: "above" as const,
                  y: convertToDisplayUnits(targetRange.high, units),
                  label: `High ${bgText(targetRange.high)}`,
                  labelPlacement: "top-left" as const,
                  labelXOffset: 4,
                  labelYOffset: 4,
                  props: {
                    label: { class: RULE_LABEL_CLASS },
                    line: {
                      class: "stroke-foreground",
                      strokeWidth: 1,
                      "stroke-dasharray": "5 3",
                    },
                  },
                },
              ]
            : []),
        ]}
        props={{
          area: { motion: { type: "tween", duration: 200 } },
          xAxis: {
            motion: { type: "tween", duration: 200 },
            ticks: HOUR_TICKS,
            format: formatHour,
            tickOcclusion: { priority: "start-end" },
          },
          tooltip: { context: { mode: "bisect-x" } },
        }}
        padding={{ top: 20, right: 20, bottom: 40, left: 20 }}
      >
        {#snippet tooltip({ context })}
          <Tooltip.Root {context}>
            {#snippet children({ data })}
              {@const d: AgpDataPoint & { hour: number } = data}
              {@const personal = personalAt(d.hour)}
              <Tooltip.Header value={`${formatHour(d.hour)} · ${bgLabel()}`} />
              <Tooltip.List>
                <Tooltip.Item
                  label="P90"
                  value={formatValue(d.percentiles?.p90)}
                  color={BAND_OUTER}
                  valueAlign="right"
                />
                <Tooltip.Item
                  label="P75"
                  value={formatValue(d.percentiles?.p75)}
                  color={BAND_INNER}
                  valueAlign="right"
                />
                <Tooltip.Item
                  label="Median"
                  value={formatValue(d.median)}
                  color={MEDIAN_COLOR}
                  valueAlign="right"
                />
                <Tooltip.Item
                  label="P25"
                  value={formatValue(d.percentiles?.p25)}
                  color={BAND_INNER}
                  valueAlign="right"
                />
                <Tooltip.Item
                  label="P10"
                  value={formatValue(d.percentiles?.p10)}
                  color={BAND_OUTER}
                  valueAlign="right"
                />
                {#if hasPersonal}
                  <Tooltip.Item
                    label="Personal high"
                    value={formatValue(personal?.high)}
                    color={PERSONAL_COLOR}
                    valueAlign="right"
                  />
                  <Tooltip.Item
                    label="Personal low"
                    value={formatValue(personal?.low)}
                    color={PERSONAL_COLOR}
                    valueAlign="right"
                  />
                {/if}
              </Tooltip.List>
            {/snippet}
          </Tooltip.Root>
        {/snippet}
      </AreaChart>
    </div>
    <ChartKey
      class="pt-2"
      items={[
        { texture: "percentile-outer", label: "10–90%", color: BAND_OUTER },
        { texture: "percentile-inner", label: "25–75%", color: BAND_INNER },
        {
          texture: "percentile-median",
          label: "Median",
          color: MEDIAN_COLOR,
          shape: "line",
        },
        ...(targetRange
          ? [
              {
                texture: "target-band" as const,
                label: `Consensus target range ${bgRange(targetRange.low, targetRange.high)}`,
              },
            ]
          : []),
        ...(hasPersonal
          ? [
              {
                texture: "glucose-target" as const,
                label: "Personal target range",
                shape: "line" as const,
              },
            ]
          : []),
      ]}
    />
  </div>
{:else}
  <div class="flex h-full w-full items-center justify-center">
    <EmptyState
      art="report-pages"
      size="compact"
      title="No pattern data"
      body="Need more readings to show your typical day"
    />
  </div>
{/if}
