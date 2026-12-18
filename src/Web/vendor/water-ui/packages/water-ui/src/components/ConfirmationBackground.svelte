<script lang="ts">
  import type { ArtworkOptions, FitMode, Surface } from '../types';
  import { getPresentation, subscribePresentation } from '../api/presentation';
  import { type PlayerReadyCallback, artworkOptionsFrom, bannerFit, hostSurface, mountPlayer, paintsStillFirst } from './helpers';
  import Still from './Still.svelte';

  let {
    palette,
    seed,
    intensity,
    durationMs,
    motion,
    quality,
    mode,
    fit,
    surface,
    onready,
    class: className = '',
  }: {
    surface?: Surface;
    /** Defaults to {@link bannerFit}. */
    fit?: FitMode;
    onready?: PlayerReadyCallback;
    class?: string;
  } & ArtworkOptions = $props();

  let frame: HTMLDivElement | undefined = $state();
  let canvas: HTMLCanvasElement | undefined = $state();
  let still: ReturnType<typeof Still> | undefined = $state();

  let presentation = $state(getPresentation());
  $effect(() => subscribePresentation((value) => (presentation = value)));
  /** These options draw the baked still first on a fresh page, so the server renders it; see `paintsStillFirst`. */
  const stillFirst = $derived(paintsStillFirst({ mode, seed, intensity, releaseAfterFinish: true }, presentation));

  // Luminous compositing saturates alpha on a dark ground, so the wash reads
  // as an opaque slab; dimming the canvas is a presentation-level correction.
  const DARK_OPACITY = 0.45;
  let darkSurface = $state(false);
  $effect(() => {
    darkSurface = (surface ?? hostSurface()) === 'dark';
  });

  $effect(() => {
    if (!frame || !canvas) return;
    return mountPlayer(
      frame,
      canvas,
      {
        artwork: 'confirmation-background',
        ...artworkOptionsFrom({ palette, seed, intensity, durationMs, motion, quality, mode }, { autoplay: 'once' }),
        fit: fit ?? bannerFit,
        surface,
        // Keeps the corner washes in a contained card's corners rather than mid-card.
        fitAnchor: 'bottom-left',
        releaseAfterFinish: true,
        paintedStill: still?.onScreen(),
        onReady: onready,
      },
    );
  });
</script>

<div
  bind:this={frame}
  aria-hidden="true"
  class="pointer-events-none absolute inset-0 overflow-hidden rounded-[inherit] {className}"
>
  <Still
    bind:this={still}
    id="confirmation-background"
    {palette}
    {surface}
    eligible={stillFirst}
    fit={fit ?? 'banner'}
    anchor="bottom-left"
    darkOpacity={DARK_OPACITY}
  />
  <canvas bind:this={canvas} class="block h-full w-full" style:visibility="hidden" style:opacity={darkSurface ? DARK_OPACITY : 1}></canvas>
</div>