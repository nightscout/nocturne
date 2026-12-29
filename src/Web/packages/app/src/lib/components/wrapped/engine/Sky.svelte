<!--
  The sky the dot field's stars sit in: a gradient and a low glow that move from dusk to dawn as
  the chapters pass, and a painted horizon in each chapter's palette.

  A chapter's sky fades in over the one before, and its horizon fades in over the last one, so a
  chapter change only composites. The story's horizons load together, so each is ready before its
  chapter.
-->
<script lang="ts">
  import { untrack } from "svelte";
  import { SvelteSet } from "svelte/reactivity";
  import { prefersReducedMotion } from "svelte/motion";
  import { CHAPTERS } from "./chapters.js";
  import type { ChapterId } from "./chapter-ids.js";
  import { shadeFor } from "./shade.js";
  import { HORIZONS, type HorizonPalette } from "./paintings.js";
  import { imageSettled } from "#lib/utils/image-settled.js";
  import { incidentalWatercolour } from "#lib/watercolour-deferral.svelte.js";

  let {
    chapter,
    ahead = [],
    wordsEnd = 0.75,
  }: {
    chapter: ChapterId;
    /** The story's horizon palettes in chapter order, loaded before their chapters. */
    ahead?: readonly HorizonPalette[];
    /** Where the words of the page end, as a share of the screen's height. */
    wordsEnd?: number;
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
  const art = incidentalWatercolour();
  const loaded = new SvelteSet<HorizonPalette>();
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
  {#each art.shown ? horizons : [] as p (p)}
    <img
      class={["horizon", { shown: p === palette && loaded.has(p) }]}
      src={HORIZONS[p]}
      alt=""
      loading="lazy"
      decoding="async"
      data-palette={p}
      {@attach imageSettled({ loaded: () => loaded.add(p) })}
    />
  {/each}
  <div
    class="shade"
    style:--shade={shadeFor(chapter, wordsEnd)}
    style:--words-end="{wordsEnd * 100}%"
  ></div>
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
    /* Wider than an upright screen, so the faded ends fall outside it. */
    max-width: none;
    transform: translateX(-50%);
    opacity: 0;
    transition: opacity 1.8s ease;
    object-fit: cover;
    object-position: bottom;
    pointer-events: none;
    mask-image:
      linear-gradient(to right, transparent, black 12%, black 88%, transparent),
      linear-gradient(to bottom, transparent, black 38%);
    mask-composite: intersect;
  }
  /* The server cannot know the preference; without a box a lazy image is not fetched. */
  :global(:root:not([data-hydrated]):is([data-save-data], [data-nwc-presentation="off"])) .horizon {
    display: none;
  }
  .horizon.shown {
    opacity: 0.75;
  }
  /* Registered, so that they move with the page rather than jump. */
  @property --words-end {
    syntax: "<percentage>";
    inherits: false;
    initial-value: 75%;
  }
  @property --shade {
    syntax: "<number>";
    inherits: false;
    initial-value: 0;
  }
  /* Keeps the night behind the words, and leaves the light under them. */
  .shade {
    position: absolute;
    inset: 0;
    background: linear-gradient(
      to bottom,
      rgb(7 12 32 / calc(var(--shade) * 0.2)),
      rgb(7 12 32 / var(--shade)) calc(var(--words-end) * 0.8),
      rgb(7 12 32 / var(--shade)) var(--words-end),
      transparent calc(var(--words-end) + 14%)
    );
    transition:
      --shade 900ms ease,
      --words-end 900ms ease;
  }
  @media (prefers-reduced-motion: reduce) {
    .shade {
      transition: none;
    }
    .layer:not(:first-child) {
      animation: none;
    }
    .horizon {
      transition: none;
    }
  }
</style>
