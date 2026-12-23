<!--
  A steps layer: each step's value as a dashed line from its start to its end, dashed risers where one
  step gives way to the next, and a filled mark with its words where a step was reached. The words of two
  marks that would meet are left at the dates.
-->
<script lang="ts">
  import { Circle, Line, Text } from "layerchart";
  import { stepMarks, WORD_PIXELS, wordsWithin } from "../layered/layered-layout.js";
  import type { ReportLayer } from "../types.js";
  import type { MarkText } from "./mark-text.js";

  interface Props {
    layer: ReportLayer;
    x: (raw: number) => number;
    y: (value: number) => number;
    paint: (css: string) => string;
    text: MarkText;
    /** The words for the time a step was reached: its date. */
    formatDate: (at: number) => string;
    /** The host's words around a reached step's date; the date alone without them. */
    reachedText?: (date: string) => string;
    /** Where the marks' words end at the latest, in pixels. */
    limit: number;
  }

  let { layer, x, y, paint, text, formatDate, reachedText, limit }: Props = $props();

  const marks = $derived(stepMarks(layer, x, y));
  const words = $derived.by(() => {
    const dates = marks.reached.map((mark) => formatDate(mark.at));
    if (!reachedText) return dates;
    const full = dates.map(reachedText);
    const meet = marks.reached.some((a, i) =>
      marks.reached.some(
        (b, j) =>
          j > i &&
          Math.abs(a.cy - b.cy) < 14 &&
          Math.abs(a.cx - b.cx) < ((full[i].length + full[j].length) * WORD_PIXELS) / 2
      )
    );
    return meet ? dates : full;
  });
</script>

{#each marks.steps as step (step.key)}
  <Line
    x1={step.x1}
    x2={step.x2}
    y1={step.y}
    y2={step.y}
    stroke={paint(step.color)}
    strokeWidth={2}
    dashArray="6 4"
    data-testid="report-layer-step"
  />
{/each}
{#each marks.risers as riser (riser.key)}
  <Line
    x1={riser.x}
    x2={riser.x}
    y1={riser.y1}
    y2={riser.y2}
    stroke={paint(riser.color)}
    strokeWidth={1.5}
    dashArray="6 4"
  />
{/each}
{#each marks.reached as mark, i (mark.key)}
  {@const place = wordsWithin(mark.cx, words[i], Math.min(limit, (mark.until ?? Infinity) - 4))}
  <Circle
    cx={mark.cx}
    cy={mark.cy}
    r={4.5}
    fill={paint(mark.color)}
    stroke={paint("var(--background)")}
    strokeWidth={1.5}
    data-testid="report-layer-reached"
  />
  <Text
    x={place.x}
    y={mark.cy - 9}
    value={words[i]}
    textAnchor={place.anchor}
    fontSize={10}
    {...text.strong}
    data-testid="report-layer-reached-date"
  />
{/each}
