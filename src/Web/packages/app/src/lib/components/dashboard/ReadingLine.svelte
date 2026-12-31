<!--
  The line from the current glucose field down to the newest reading of the chart. It is decoration:
  the field says all of it in words. Put it in a positioned box that is exactly the chart's card, so
  that y 0 is the seam between the two, and the chart's reported pixels are its own.
-->
<script lang="ts">
  import type { GlucoseFieldTone } from "#lib/utils/glucose-field-text.svelte.js";
  import { PAIR_HOLD_MS } from "#lib/stores/current-glucose-status.svelte.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { isReadingOf } from "./glucose-chart/engine/newest-reading-position.svelte.js";
  import type { ChartJoin } from "./chart-join.svelte.js";
  import { LINE_WIDTH, readingLinePath, type FieldEdges } from "./reading-line-path.js";

  const { join }: { join: ChartJoin } = $props();

  const realtimeStore = getRealtimeStore();
  const gradient = $props.id();

  /**
   * The colour at the reading: the range's own, as on the field, and on a dark page its text grade,
   * since the dark fields are too dark for a thin line.
   */
  const pointColors = (tone: GlucoseFieldTone) =>
    tone === "old" || tone === "unset" || tone === "none"
      ? { light: "var(--muted-foreground)", dark: "var(--muted-foreground)" }
      : { light: `var(--glucose-${tone})`, dark: `var(--glucose-${tone}-text)` };

  let layer = $state<SVGSVGElement>();
  let edges = $state.raw<FieldEdges | null>(null);

  $effect(() => {
    const { field } = join;
    if (!layer || !field) return;
    const box = layer;
    const measure = () => {
      const origin = box.getBoundingClientRect().left;
      const { left, right } = field.getBoundingClientRect();
      const next = { left: left - origin, right: right - origin };
      if (edges?.left !== next.left || edges.right !== next.right) edges = next;
    };
    const observer = new ResizeObserver(measure);
    observer.observe(box);
    observer.observe(field);
    return () => observer.disconnect();
  });

  const differs = $derived(
    join.reading !== null &&
      join.shown.mills !== undefined &&
      join.shown.mills <= realtimeStore.nowMinute &&
      !isReadingOf(join.reading.time, join.shown.mills)
  );
  // The chart draws a live reading of the running minute when that minute ends, and can learn of it
  // later than the field, so only a difference that stays after both counts.
  let apart = $state(false);
  $effect(() => {
    if (!differs) {
      apart = false;
      return;
    }
    const timer = setTimeout(() => (apart = true), PAIR_HOLD_MS);
    return () => clearTimeout(timer);
  });

  const tone = $derived(join.shown.tone);
  const target = $derived(
    join.reading && edges && tone !== "none" && !apart
      ? {
          ...join.reading,
          tone,
          point: join.atReading
            ? pointColors(join.atReading.tone)
            : { light: join.reading.color, dark: join.reading.color },
          seam: join.covered,
          path: readingLinePath(
            { x: join.reading.x, y: join.reading.y - join.covered },
            { left: edges.left - join.grow, right: edges.right }
          ),
        }
      : null
  );
  const shows = $derived(target?.path != null);

  // What was last drawn stays while it fades, and through a moment without a position.
  let drawn = $state.raw<typeof target>(null);
  $effect.pre(() => {
    if (target?.path) drawn = target;
  });
  const now = $derived(target?.path ? target : drawn);
</script>

<svg
  bind:this={layer}
  class="layer print:hidden"
  class:gone={!shows}
  aria-hidden="true"
  data-testid="reading-line"
  data-shows={shows}
>
  {#if now?.path}
    {@const { x, seam, path, point } = now}
    {@const y = now.y - seam}
    <g
      class="line"
      transform="translate(0 {seam})"
      style:--field="var(--glucose-field-{now.tone})"
      style:--point-light={point.light}
      style:--point-dark={point.dark}
    >
      {#if now.tone === "old"}
        <path class="stroke dotted" d={path.whole} />
        <circle class="hollow" cx={x} cy={y} r="5.5" />
      {:else}
        <defs>
          <linearGradient
            id={gradient}
            gradientUnits="userSpaceOnUse"
            x1="0"
            x2="0"
            y1={path.dripEnd}
            y2={y}
          >
            <stop offset="0" stop-color="var(--field)" />
            <stop offset="1" stop-color="var(--point)" />
          </linearGradient>
        </defs>
        <path class="edge" d={path.edge} />
        <path class="drip" d={path.drip} />
        <path class="stroke" d={path.line} stroke="url(#{gradient})" stroke-width={LINE_WIDTH} />
        <circle class="halo" cx={x} cy={y} r="10" />
        <circle class="point" cx={x} cy={y} r="6.5" />
      {/if}
    </g>
  {/if}
</svg>

<style>
  .layer {
    position: absolute;
    inset: 0;
    width: 100%;
    height: 100%;
    overflow: visible;
    pointer-events: none;
    transition: opacity 200ms;
  }

  /* The wait before the fade carries the line over a moment in which the chart has no position. */
  .layer.gone {
    opacity: 0;
    transition: opacity 200ms 150ms;
  }

  .line {
    --point: var(--point-light);
    --surface: var(--background);
    animation: drop 500ms ease-out;
  }

  :global(.dark) .line {
    --point: var(--point-dark);
  }

  .edge {
    fill: none;
    stroke: var(--surface);
    stroke-width: 6;
  }

  @media (min-width: 768px) {
    @container (min-width: 42rem) {
      .line {
        --surface: var(--card);
      }
    }
  }

  .drip {
    fill: var(--field);
  }

  .stroke {
    fill: none;
  }

  .dotted {
    stroke: var(--point);
    stroke-width: 1.5;
    stroke-dasharray: 2 4;
  }

  .halo {
    fill: var(--point);
    opacity: 0.22;
  }

  .point {
    fill: var(--point);
    stroke: var(--surface);
    stroke-width: 2;
  }

  .hollow {
    fill: var(--surface);
    stroke: var(--point);
    stroke-width: 2.25;
  }

  @keyframes drop {
    from {
      clip-path: inset(-20px -100vw 100% -100vw);
    }
    to {
      clip-path: inset(-20px -100vw -20px -100vw);
    }
  }

  @keyframes appear {
    from {
      opacity: 0;
    }
  }

  @media (prefers-reduced-motion: reduce) {
    .line {
      animation: appear 200ms;
    }
  }
</style>
