<script lang="ts">
  import { type ArtworkId, type ArtworkOptions, type FitMode, type IconArtworkSource, type Surface } from '../types';
  import { getPresentation, subscribePresentation } from '../api/presentation';
  import { iconAssetId } from '../api/palette-defaults';
  import { iconSvg } from '../api/scenes';
  import type { CropWindow } from '../types';
  import type { PlayerProgressCallback } from '../api/playback';
  import { type PlayerReadyCallback, type PlayerStateCallback, hostSurface, mountPlayer, paintsStillFirst } from './helpers';
  import Still from './Still.svelte';

  let {
    artwork,
    icon,
    palette,
    seed,
    intensity,
    durationMs,
    easing,
    tail,
    motion,
    quality,
    mode,
    autoplay,
    fit,
    crop,
    surface,
    position = 'relative',
    assetBaseUrl,
    releaseAfterFinish,
    priority,
    sizeHint,
    onready,
    onstatechange,
    onprogress,
    class: className = '',
  }: {
    artwork?: ArtworkId;
    /** A Lucide icon source; takes precedence over `artwork`. */
    icon?: IconArtworkSource;
    /**
     * Defaults to the host theme: `.dark`/`.light` on `<html>`, then its computed `color-scheme`, then `prefers-color-scheme`.
     *
     * A server cannot see the theme, so without this it renders the still for
     * both surfaces and CSS shows the host's; pass it where the server knows
     * (a theme cookie) and only that one is in the markup.
     */
    surface?: Surface;
    /** `contain` (default) preserves the artwork's aspect; `fill` stretches to the container. */
    fit?: FitMode;
    crop?: CropWindow;
    /**
     * The frame's `position`. The canvas is absolute within it, so the frame
     * has to be a containing block; any value but `static` is one. Set
     * `absolute` or `fixed` to place the artwork itself rather than wrapping
     * it in a positioned element.
     */
    position?: 'relative' | 'absolute' | 'fixed' | 'sticky';
    assetBaseUrl?: string;
    /**
     * Lets go of the live engine once the reveal has finished and its frame
     * is on screen, keeping the pixels: a mounted artwork then holds no live
     * slot and no GPU memory. Defaults on unless `autoplay` is `never`, whose
     * host drives the player (`seek`, `play`) and needs it alive.
     */
    releaseAfterFinish?: boolean;
    /**
     * Marks artwork the page opens on (above the fold, or its largest paint).
     * Its server-rendered still is then fetched at high priority, and eagerly
     * where `surface` is given; otherwise the still loads lazily, as it comes
     * near the viewport.
     */
    priority?: boolean;
    /**
     * The long edge the artwork is shown at, in CSS px, where the host knows
     * it. The server-rendered still is the 128 px file at 64 px and under,
     * and the 512 px one otherwise.
     */
    sizeHint?: number;
    /** See `MountOptions.onReady`. */
    onready?: PlayerReadyCallback;
    /** Fires on every player state change, including settling on `none`, where `onready` never fires. */
    onstatechange?: PlayerStateCallback;
    /** See `PlayerProgressCallback`. */
    onprogress?: PlayerProgressCallback;
    class?: string;
  } & ArtworkOptions = $props();

  let frame: HTMLDivElement | undefined = $state();
  let canvas: HTMLCanvasElement | undefined = $state();
  let still: ReturnType<typeof Still> | undefined = $state();

  let presentation = $state(getPresentation());
  $effect(() => subscribePresentation((value) => (presentation = value)));
  /** Turned off, an icon keeps its meaning as the plain Lucide glyph; anything else draws nothing. */
  const plainIcon = $derived(presentation === 'off' && icon ? iconSvg(icon.icon, surface ?? hostSurface()) : undefined);

  const releases = $derived(releaseAfterFinish ?? autoplay !== 'never');
  /** Whether the first thing this artwork shows on a fresh page is its still, which the server then renders. */
  const stillFirst = $derived(paintsStillFirst({ mode, seed, intensity, releaseAfterFinish: releases }, presentation));

  $effect(() => {
    if (plainIcon) return;
    if (!frame || !canvas) return;
    return mountPlayer(
      frame,
      canvas,
      {
        artwork,
        icon,
        palette,
        seed,
        intensity,
        durationMs,
        easing,
        tail,
        motion,
        quality,
        mode,
        autoplay,
        fit,
        crop,
        surface,
        assetBaseUrl,
        releaseAfterFinish: releases,
        paintedStill: still?.onScreen(),
        onReady: onready,
        onStateChange: onstatechange,
        onProgress: onprogress,
      },
    );
  });
</script>

<div
  bind:this={frame}
  class="nwc-frame {className}"
  class:nwc-absolute={position === 'absolute'}
  class:nwc-fixed={position === 'fixed'}
  class:nwc-sticky={position === 'sticky'}
  aria-hidden="true"
  role="presentation"
>
  {#if plainIcon}
    <div class="nwc-plain-icon">{@html plainIcon}</div>
  {:else}
    <Still
      bind:this={still}
      id={icon ? iconAssetId(icon.name) : artwork}
      {icon}
      {palette}
      {surface}
      {assetBaseUrl}
      {sizeHint}
      eligible={stillFirst}
      {fit}
      {crop}
      {priority}
    />
    <canvas bind:this={canvas} style:visibility="hidden"></canvas>
  {/if}
</div>

<style>
  .nwc-frame {
    position: relative;
    overflow: hidden;
  }
  .nwc-absolute { position: absolute; }
  .nwc-fixed { position: fixed; }
  .nwc-sticky { position: sticky; }
  canvas, .nwc-plain-icon {
    position: absolute;
    inset: 0;
    display: block;
  }
  .nwc-plain-icon :global(svg) {
    display: block;
    width: 100%;
    height: 100%;
  }
</style>
