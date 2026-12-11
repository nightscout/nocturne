<!--
  The sky the dot field's stars sit in: a gradient and a low glow that move from dusk to dawn as
  the chapters pass, and a painted horizon in each chapter's palette.

  A chapter's sky fades in over the one before, and its horizon fades in over the last one, so a
  chapter change only composites. Each horizon is painted once, as a still: the current one first,
  then the story's others while the page is idle, so no chapter change waits on the paint.
-->
<script lang="ts">
  import { untrack } from "svelte";
  import { prefersReducedMotion } from "svelte/motion";
  import { mountPlayer, type PaletteId, type PlayerState } from "water-ui";
  import { CHAPTERS } from "./chapters.js";
  import type { ChapterId } from "./chapter-ids.js";
  import { horizonScene } from "./horizon-wash.js";

  let {
    chapter,
    ahead = [],
  }: {
    chapter: ChapterId;
    /** The story's horizon palettes in chapter order, painted ahead while the page is idle. */
    ahead?: readonly PaletteId[];
  } = $props();

  const palette = $derived(CHAPTERS[chapter].palette);

  /** The skies on screen, oldest first: the newest fades in over the ones before, which then go. */
  let skies = $state([{ id: 0, chapter: untrack(() => chapter) }]);
  let nextSky = 1;

  $effect.pre(() => {
    const next = chapter;
    untrack(() => {
      if (skies.at(-1)?.chapter === next) return;
      const sky = { id: nextSky++, chapter: next };
      skies = prefersReducedMotion.current ? [sky] : [...skies, sky];
    });
  });

  function arrived(id: number) {
    skies = skies.filter((sky) => sky.id >= id);
  }

  /** Every horizon the story may show, in a fixed order so a layer never moves. */
  const horizons = $derived([...new Set([...ahead, palette])]);
  /** Horizons whose painted still stays on its canvas. */
  let kept = $state<PaletteId[]>([]);
  let painted = $state<PaletteId[]>([]);
  const mounted = $derived(kept.includes(palette) ? kept : [...kept, palette]);

  let idle: (() => void) | undefined;
  $effect(() => () => idle?.());

  /** The next horizon to paint, from the current one on. */
  function nextHorizon(): PaletteId | undefined {
    const from = Math.max(0, horizons.indexOf(palette));
    for (let k = 0; k < horizons.length; k++) {
      const p = horizons[(from + k) % horizons.length]!;
      if (!mounted.includes(p)) return p;
    }
    return undefined;
  }

  function paintAheadWhenIdle() {
    idle?.();
    const paint = () => {
      idle = undefined;
      const next = nextHorizon();
      if (next) kept = [...kept, next];
    };
    if (typeof requestIdleCallback === "function") {
      const handle = requestIdleCallback(paint, { timeout: 4000 });
      idle = () => cancelIdleCallback(handle);
    } else {
      const handle = setTimeout(paint, 500);
      idle = () => clearTimeout(handle);
    }
  }

  function done(p: PaletteId) {
    if (!kept.includes(p)) kept = [...kept, p];
    if (!painted.includes(p)) painted = [...painted, p];
    paintAheadWhenIdle();
  }

  function horizon(p: PaletteId) {
    return (frame: HTMLElement) => {
      const canvas = frame.querySelector("canvas");
      if (!canvas) return;
      let settled = false;
      return mountPlayer(frame, canvas, {
        scene: (module, width, height, dpr) =>
          horizonScene(module, width, height, { palette: p, dpr }),
        fit: "fill",
        surface: "dark",
        autoplay: "never",
        releaseAfterFinish: true,
        liveStill: true,
        onStateChange: (state: PlayerState) => {
          if (settled || !(state.finished || state.mode === "none" || state.error)) return;
          settled = true;
          done(p);
        },
      });
    };
  }
</script>

<div class="sky" aria-hidden="true">
  {#each skies as sky (sky.id)}
    {@const look = CHAPTERS[sky.chapter].sky}
    <div
      class="layer"
      style:--sky-top={look.top}
      style:--sky-mid={look.mid}
      style:--sky-low={look.low}
      onanimationend={() => arrived(sky.id)}
    >
      <div
        class="glow"
        style:--sky-glow={look.glow}
        style:--sky-light={0.45 + look.light * 0.55}
      ></div>
    </div>
  {/each}
  {#each horizons as p (p)}
    <div class={["horizon", { shown: p === palette && painted.includes(p) }]}>
      {#if mounted.includes(p)}
        <div class="wash" data-testid="wrapped-horizon" data-palette={p} {@attach horizon(p)}>
          <canvas class="block size-full"></canvas>
        </div>
      {/if}
    </div>
  {/each}
</div>

<style>
  .sky {
    position: fixed;
    inset: 0;
    overflow: hidden;
    background: #0b1120;
  }
  .layer {
    position: absolute;
    inset: 0;
    overflow: hidden;
    background: linear-gradient(
      to bottom,
      var(--sky-top) 0%,
      var(--sky-mid) 58%,
      var(--sky-low) 100%
    );
  }
  .layer:not(:first-child) {
    animation: sky-in 1.8s ease both;
  }
  @keyframes sky-in {
    from {
      opacity: 0;
    }
  }
  .glow {
    background: radial-gradient(ellipse at 60% 100%, var(--sky-glow), transparent 65%);
    opacity: var(--sky-light);
    position: absolute;
    left: -20%;
    right: -20%;
    bottom: -18%;
    height: 60%;
  }
  .horizon {
    position: absolute;
    left: 50%;
    bottom: -2%;
    width: min(max(100vw, 100dvh * 9 / 16 * 1.5), 100dvh * 0.66 * 3);
    aspect-ratio: 3;
    max-height: 22dvh;
    transform: translateX(-50%);
    opacity: 0;
    transition: opacity 1.8s ease;
    mask-image: linear-gradient(to right, transparent, black 12%, black 88%, transparent);
  }
  .horizon.shown {
    opacity: 0.75;
  }
  .wash {
    position: absolute;
    inset: 0;
    overflow: hidden;
    pointer-events: none;
    mask-image: linear-gradient(to bottom, transparent, black 38%);
  }
  @media (prefers-reduced-motion: reduce) {
    .layer:not(:first-child) {
      animation: none;
    }
    .horizon {
      transition: none;
    }
  }
</style>
