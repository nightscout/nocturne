<script lang="ts">
  import { Circle, Line, getChartContext } from "layerchart";
  import type { AlertReplayEvent } from "@nocturne/api-client";
  import { isEnd, isSilent, type AlertSpan } from "./replaySpans";
  import { severityVar } from "./severity";

  interface Marker {
    ev: AlertReplayEvent;
    tMs: number;
  }

  interface Props {
    firedMarkers: Marker[];
    /** The time each alert was active, drawn as a bar under its markers. */
    spans: AlertSpan[];
    currentDate: Date | null;
    /** The rule under edit. Its markers are drawn larger, with a ring. */
    highlightRuleId?: string;
  }

  let { firedMarkers, spans, currentDate, highlightRuleId }: Props = $props();

  const chartCtx = getChartContext();
  const xScale = $derived(chartCtx.xScale);
  const height = $derived(chartCtx.height);
</script>

{#each spans as span, i (`${span.ruleId ?? "x"}:${span.startMs}:${i}`)}
  <Line
    data-testid="alert-span"
    data-open={span.open}
    x1={xScale(new Date(span.startMs))}
    x2={xScale(new Date(span.endMs))}
    y1={height - 8}
    y2={height - 8}
    stroke={severityVar(span.severity)}
    strokeWidth={4}
    dashArray={span.silent ? "2 2" : undefined}
    opacity={span.silent ? 0.3 : 0.5}
  />
{/each}
{#each firedMarkers as m, i (`${m.ev.ruleId ?? "x"}:${m.tMs}:${m.ev.kind ?? ""}:${i}`)}
  {@const px = xScale(new Date(m.tMs))}
  {@const color = severityVar(m.ev.severity)}
  {@const isResolved = isEnd(m.ev.kind)}
  {@const isSuppressed = isSilent(m.ev.kind)}
  {@const isHighlighted = highlightRuleId !== undefined && m.ev.ruleId === highlightRuleId}
  {#if isHighlighted}
    <Circle
      cx={px}
      cy={height - 8}
      r={8}
      fill="none"
      stroke={color}
      strokeWidth={1.5}
      opacity={0.5}
    />
  {/if}
  <Line
    x1={px}
    x2={px}
    y1={isHighlighted ? 0 : height - 20}
    y2={height - 8}
    stroke={color}
    strokeWidth={isHighlighted ? 2 : 1.5}
    dashArray={isSuppressed ? "2 2" : undefined}
    opacity={isSuppressed ? 0.6 : 1}
  />
  <Circle
    cx={px}
    cy={height - 8}
    r={isHighlighted ? 5 : 4}
    fill={isResolved || isSuppressed ? "none" : color}
    stroke={color}
    strokeWidth={isResolved || isSuppressed ? 1.5 : 0}
    opacity={isSuppressed ? 0.6 : 1}
  />
{/each}
{#if currentDate}
  {@const px = xScale(currentDate)}
  <Line x1={px} x2={px} y1={0} y2={height} class="stroke-foreground/80" strokeWidth={1.5} />
{/if}
