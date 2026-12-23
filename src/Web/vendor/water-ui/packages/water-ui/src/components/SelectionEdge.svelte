<script lang="ts">
  import { ACCENT_DURATION_MS, type ArtworkOptions, type FitMode, type Surface } from '../types';
  import { getPresentation, subscribePresentation } from '../api/presentation';
  import { type PlayerReadyCallback, artworkOptionsFrom, mountPlayer, paintsStillFirst } from './helpers';
  import Still from './Still.svelte';

  let {
    active = false,
    side = 'left',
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
    active?: boolean;
    side?: 'left' | 'top';
    surface?: Surface;
    /** `fill` (default) runs the stroke the item's full length; `contain` keeps the artwork's aspect. */
    fit?: FitMode;
    onready?: PlayerReadyCallback;
    class?: string;
  } & ArtworkOptions = $props();

  let frame: HTMLSpanElement | undefined = $state();
  let canvas: HTMLCanvasElement | undefined = $state();
  let still: ReturnType<typeof Still> | undefined = $state();

  let presentation = $state(getPresentation());
  $effect(() => subscribePresentation((value) => (presentation = value)));
  /** These options draw the baked still first on a fresh page, so the server renders it; see `paintsStillFirst`. */
  const stillFirst = $derived(paintsStillFirst({ mode, seed, intensity, releaseAfterFinish: true }, presentation));

  $effect(() => {
    if (!active || !frame || !canvas) return;
    return mountPlayer(
      frame,
      canvas,
      {
        artwork: 'selection-edge',
        ...artworkOptionsFrom({ palette, seed, intensity, durationMs, motion, quality, mode }, { autoplay: 'once', durationMs: ACCENT_DURATION_MS }),
        fit: fit ?? 'fill',
        surface,
        releaseAfterFinish: true,
        paintedStill: still?.onScreen(),
        onReady: onready,
      },
    );
  });
</script>

<span
  bind:this={frame}
  aria-hidden="true"
  class="pointer-events-none absolute {side === 'left' ? 'inset-y-0 left-0 w-4' : 'inset-x-0 top-0 h-4'} {className}"
>
  {#if active}
    <Still bind:this={still} id="selection-edge" {palette} {surface} eligible={stillFirst} fit={fit ?? 'fill'} />
    <canvas bind:this={canvas} class="block h-full w-full" style:visibility="hidden"></canvas>
  {/if}
</span>