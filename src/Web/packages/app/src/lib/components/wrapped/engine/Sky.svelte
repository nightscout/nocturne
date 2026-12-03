<!--
  The sky the dot field's stars sit in: a gradient and a low glow that move from dusk to dawn as
  the chapters pass, and a painted horizon that repaints in each chapter's palette.
-->
<script lang="ts">
  import { prefersReducedMotion } from "svelte/motion";
  import { mountPlayer } from "water-ui";
  import { CHAPTERS, type ChapterId } from "./chapters.svelte.js";
  import { horizonScene } from "./horizon-wash.js";

  let { chapter }: { chapter: ChapterId } = $props();

  const look = $derived(CHAPTERS[chapter]);
  /** Read on its own, so a chapter with the same palette leaves the wash as it is. */
  const palette = $derived(look.palette);

  function horizon(palette: (typeof CHAPTERS)[ChapterId]["palette"]) {
    return (frame: HTMLElement) => {
      const canvas = frame.querySelector("canvas");
      if (!canvas) return;
      return mountPlayer(frame, canvas, {
        scene: (module, width, height, dpr) => horizonScene(module, width, height, { palette, dpr }),
        fit: "fill",
        surface: "dark",
        durationMs: 3000,
        releaseAfterFinish: true,
        liveStill: true,
        startFinished: prefersReducedMotion.current,
      });
    };
  }
</script>

<div
  class="sky"
  aria-hidden="true"
  style:--sky-top={look.sky.top}
  style:--sky-mid={look.sky.mid}
  style:--sky-low={look.sky.low}
  style:--sky-glow={look.sky.glow}
  style:--sky-light={look.sky.light}
>
  <div class="glow"></div>
  {#key palette}
    <div class="horizon">
      <div class="wash" data-testid="wrapped-horizon" {@attach horizon(palette)}>
        <canvas class="block size-full"></canvas>
      </div>
    </div>
  {/key}
</div>

<style>
  /* Registered as colours so a chapter change moves the night on rather than cutting it. */
  @property --sky-top {
    syntax: "<color>";
    inherits: true;
    initial-value: #0b1120;
  }
  @property --sky-mid {
    syntax: "<color>";
    inherits: true;
    initial-value: #0b1120;
  }
  @property --sky-low {
    syntax: "<color>";
    inherits: true;
    initial-value: #0b1120;
  }
  @property --sky-glow {
    syntax: "<color>";
    inherits: true;
    initial-value: #0b1120;
  }
  @property --sky-light {
    syntax: "<number>";
    inherits: true;
    initial-value: 0;
  }

  .sky {
    position: fixed;
    inset: 0;
    overflow: hidden;
    background: linear-gradient(to bottom, var(--sky-top) 0%, var(--sky-mid) 58%, var(--sky-low) 100%);
    transition:
      --sky-top 1.8s ease,
      --sky-mid 1.8s ease,
      --sky-low 1.8s ease,
      --sky-glow 1.8s ease,
      --sky-light 1.8s ease;
  }
  .glow {
    position: absolute;
    left: -20%;
    right: -20%;
    bottom: -18%;
    height: 60%;
    background: radial-gradient(ellipse at 60% 100%, var(--sky-glow), transparent 65%);
    opacity: calc(0.45 + var(--sky-light) * 0.55);
  }
  .horizon {
    position: absolute;
    left: 50%;
    bottom: -2%;
    width: min(max(100vw, 100dvh * 9 / 16 * 1.5), 100dvh * 0.66 * 3);
    aspect-ratio: 3;
    max-height: 22dvh;
    transform: translateX(-50%);
    opacity: 0.75;
    mask-image: linear-gradient(to right, transparent, black 12%, black 88%, transparent);
  }
  .wash {
    position: absolute;
    inset: 0;
    overflow: hidden;
    pointer-events: none;
    mask-image: linear-gradient(to bottom, transparent, black 38%);
  }
  @media (prefers-reduced-motion: reduce) {
    .sky {
      transition: none;
    }
  }
</style>
