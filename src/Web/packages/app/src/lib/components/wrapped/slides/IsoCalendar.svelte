<!--
  The window as a calendar that tips back into a skyline: one column per day, as tall as that
  day's time in range, the full days lit. The dot field lands the days flat first, then hands
  over to the chart.
-->
<script lang="ts">
  import type { WrappedDay } from "@nocturne/api-client";
  import { scaleBand } from "d3-scale";
  import { Cell, Chart, Layer, isometric } from "layerchart";
  import { onMount } from "svelte";
  import { cubicInOut } from "svelte/easing";
  import { Tween, prefersReducedMotion } from "svelte/motion";
  import { weekdayOfIso } from "../formations/formations.js";

  interface Props {
    days: readonly WrappedDay[];
    /** 1 when the chart shows, 2 when it tilts and the dots leave. */
    onphase?: (phase: number) => void;
  }

  let { days, onphase }: Props = $props();

  interface Column {
    week: number;
    weekday: number;
    tir: number;
    full: boolean;
  }

  const columns = $derived.by((): Column[] => {
    const lead = weekdayOfIso(days[0]?.date);
    return days.map((d, i) => ({
      week: Math.floor((i + lead) / 7),
      weekday: (i + lead) % 7,
      tir: (d.tirPercent ?? 0) / 100,
      full: d.full ?? false,
    }));
  });

  let el: HTMLDivElement | undefined = $state();
  let phase = $state(0);
  let paints = $state({ range: "#4ade80", accent: "#c4b4ff" });
  const grow = new Tween(0, { duration: 1800, easing: cubicInOut });

  const tilted = $derived(phase >= 2);
  const view = $derived(
    isometric({
      rotate: tilted ? -22 : 0,
      tilt: tilted ? 58 : 0,
      motion: {
        type: "tween",
        duration: prefersReducedMotion.current ? 0 : 1600,
        easing: cubicInOut,
      },
    })
  );

  onMount(() => {
    if (!el) return;
    const css = getComputedStyle(el);
    paints = {
      range: css.getPropertyValue("--glucose-in-range").trim() || paints.range,
      accent: css.getPropertyValue("--chapter-accent").trim() || paints.accent,
    };
    const step = (to: number) => {
      phase = to;
      onphase?.(to);
    };
    if (prefersReducedMotion.current) {
      step(2);
      grow.set(1, { duration: 0 });
      return;
    }
    const timers = [
      setTimeout(() => step(1), 2000),
      setTimeout(() => step(2), 2500),
      setTimeout(() => (grow.target = 1), 3300),
    ];
    return () => timers.forEach(clearTimeout);
  });
</script>

<div class="iso" class:shown={phase >= 1} bind:this={el} aria-hidden="true">
  <Chart
    data={columns}
    x="week"
    y="weekday"
    xScale={scaleBand().paddingInner(0.18)}
    yScale={scaleBand().paddingInner(0.18)}
    z={(d: Column) => d.tir * grow.current}
    zDomain={[0, 1]}
    zRange={[0, 90]}
    {view}
  >
    <Layer type="canvas">
      <Cell
        x="week"
        y="weekday"
        fill={(d: Column) => (d.full ? paints.accent : paints.range)}
        fillOpacity={(d: Column) => (d.full ? 1 : 0.2 + d.tir * 0.55)}
      />
    </Layer>
  </Chart>
</div>

<style>
  .iso {
    position: absolute;
    inset: 0;
    opacity: 0;
    transition: opacity 500ms ease;
  }
  .iso.shown {
    opacity: 1;
  }
</style>
