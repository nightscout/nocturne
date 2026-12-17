<!--
  A markers layer: the dashboard's bolus and carb glyphs (a long-acting injection as a bolus in the
  basal colour, a BG check as a ring) at their amounts, on the track's first line where it has one,
  with its amount written beside it where it is clear of the last one written; the tooltip has every
  amount. Whether a bolus was the algorithm's (drawn outlined) is the API's. No glyph is drawn without
  the chart's words.
-->
<script lang="ts">
  import { Circle, Path, Text } from "layerchart";
  import type { ChartLabels } from "../../labels.js";
  import { markerPath } from "../static/static-marks.js";
  import { labelledGlyphs, placeGlyphs, type TrackBand } from "../layered/layered-layout.js";
  import { formatDisplayGlucoseText } from "@nocturne/ui/glucose";
  import type { ChartFormat } from "../../format.js";
  import { glucoseUnitsOf, type ReportLayer, type ReportTrack } from "../types.js";
  import type { MarkText } from "./mark-text.js";

  interface Props {
    layer: ReportLayer;
    track: ReportTrack;
    band: TrackBand;
    x: (raw: number) => number;
    yOf: (layer: ReportLayer) => ((value: number) => number) | null;
    paint: (css: string) => string;
    labels?: ChartLabels;
    text: MarkText;
    format: ChartFormat;
  }

  let { layer, track, band, x, yOf, paint, labels, text, format }: Props = $props();

  const glyphs = $derived(placeGlyphs(layer, track, band, x, yOf));
  /** The pixels an amount takes, so two written amounts of one kind never touch. */
  const AMOUNT_ROOM = 30;
  const written = $derived(labelledGlyphs(glyphs, AMOUNT_ROOM));

  const COLORS = {
    bolus: "var(--insulin-bolus)",
    carbs: "var(--carbs)",
    basal_injection: "var(--insulin-basal)",
    bg_check: "var(--foreground)",
  } as const;

  const glucoseField = $derived(track.layers.flatMap((l) => l.fields).find((f) => f.glucoseScale));

  function amountText(kind: keyof typeof COLORS, amount: number, words: ChartLabels): string {
    if (kind === "carbs") return words.carbAmount(String(Math.round(amount)));
    if (kind === "bg_check") return formatDisplayGlucoseText(amount, glucoseUnitsOf(glucoseField ?? {}), format.locale);
    return words.insulinAmount(amount.toFixed(1));
  }
</script>

{#if labels}
  {#each glyphs as glyph (glyph.key)}
    {@const color = paint(COLORS[glyph.kind])}
    {#if glyph.kind === "bg_check"}
      <Circle cx={glyph.x} cy={glyph.y} r={4} fill="none" stroke={color} strokeWidth={1.5} data-testid="report-marker" />
    {:else}
      <Path
        pathData={markerPath(glyph.kind === "carbs" ? "carbs" : "bolus", glyph.x, glyph.y)}
        fill={glyph.automatic ? "none" : color}
        stroke={glyph.automatic ? color : "none"}
        strokeWidth={1.5}
        opacity={0.9}
        data-testid="report-marker"
      />
    {/if}
    {#if written.has(glyph.key)}
    <Text
      x={glyph.x}
      y={glyph.kind === "carbs" ? glyph.y - 11 : glyph.kind === "bg_check" ? glyph.y - 8 : glyph.y + 20}
      value={amountText(glyph.kind, glyph.amount, labels)}
      textAnchor="middle"
      fontSize={10}
      {...text.strong}
      fill={color}
    />
    {/if}
  {/each}
{/if}
