<script lang="ts">
  import { Rule } from "layerchart";
  import { getGlucoseChartContext } from "../context.svelte.js";
  import { dashOf } from "../print/patterns.js";

  interface Props {
    level: "high" | "low" | "veryHigh" | "veryLow" | "targetLow" | "targetHigh";
    class?: string;
    strokeDasharray?: string;
  }

  let {
    level,
    class: className = "",
    strokeDasharray = dashOf("target-range-limit"),
  }: Props = $props();

  const ctx = getGlucoseChartContext();
  // Use the same glucose scale as GlucoseTrack's Spline — maps threshold
  // into the chart's y-domain so it aligns with the glucose line. Target
  // levels are nullable (no profile), and so are the thresholds while they
  // are not known. An absent level draws nothing.
  const value = $derived(ctx.view.thresholds?.[level]);
  const y = $derived(value == null ? null : ctx.layout.glucose.scale(value));
</script>

{#if y != null}
  <!-- layerchart's Line writes its own stroke-dasharray from `dashArray`, overriding a passed attribute. -->
  <Rule {y} class={className} dashArray={strokeDasharray} />
{/if}
