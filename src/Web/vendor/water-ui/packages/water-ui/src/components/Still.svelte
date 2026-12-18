<script lang="ts" module>
  import type { StillSource } from '../api/still-assets';

  /** What one instance has on screen before any canvas frame: its baked stills, an icon's plain glyph, or nothing. */
  interface Painted {
    kind: 'still' | 'glyph' | 'none';
    /** The props the markup was rendered for; a client keeps the server's markup only while they hold. */
    key: string;
    /** One, or the light and the dark where the surface is not known. */
    stills: StillSource[];
  }

  const NOTHING: Painted = { kind: 'none', key: '', stills: [] };

  /**
   * The stills the server rendered for the instance `uid`, read back from its
   * markup. The client has no synchronous name for a bundled file (the URL
   * map is a chunk of its own), and it must render what the server did, so
   * the markup is where it learns them.
   */
  function serverPainted(uid: string): Painted | undefined {
    const nodes = Array.from(document.querySelectorAll<HTMLElement>(`[data-nwc-still="${uid}"]`));
    const first = nodes[0];
    if (!first) return undefined;
    const key = first.dataset.nwcKey ?? '';
    if (first.dataset.nwcKind === 'glyph') return { kind: 'glyph', key, stills: [] };
    const stills: StillSource[] = [];
    for (const node of nodes) {
      const img = node.querySelector('img');
      const webp = img?.getAttribute('src');
      const surface = node.dataset.nwcVariant;
      if (!img || !webp || (surface !== 'light' && surface !== 'dark')) return undefined;
      stills.push({
        surface,
        avif: node.querySelector('source')?.getAttribute('srcset') ?? undefined,
        webp,
        width: Number(img.getAttribute('width')),
        height: Number(img.getAttribute('height')),
      });
    }
    return { kind: 'still', key, stills };
  }
</script>

<script lang="ts">
  import { untrack } from 'svelte';
  import type { PaintedStill } from '../api/playback';
  import { iconSvg } from '../api/scenes';
  import { SMALL_STILL_CSS_EDGE, stillSource } from '../api/still-assets';
  import type { CropWindow, IconArtworkSource, PaletteId, Surface } from '../types';
  import { type FitAnchor, pinHostSurface } from './helpers';

  /**
   * The finished still as an element, rendered on the server so the browser
   * paints it from the HTML alone, and kept through hydration until the
   * canvas above it has a frame of its own (see `PaintedStill`). Mounted on
   * the client alone it renders nothing: the player draws to the canvas as
   * it always has.
   *
   * It fills its parent, which has to be a containing block, and sits before
   * the canvas so the canvas paints over it.
   */
  let {
    id,
    icon,
    palette,
    surface,
    assetBaseUrl,
    sizeHint,
    eligible,
    fit = 'contain',
    anchor = 'center',
    crop,
    priority = false,
    darkOpacity,
  }: {
    /** The asset id: an artwork, or `lucide-<name>`. */
    id: string | undefined;
    /** An icon with no baked still paints its plain glyph. */
    icon?: IconArtworkSource;
    palette?: PaletteId;
    /** Absent, both surfaces are rendered and CSS shows the host's. */
    surface?: Surface;
    assetBaseUrl?: string;
    sizeHint?: number;
    /** See `paintsStillFirst`. */
    eligible: boolean;
    /** `banner` is `bannerFit`, decided by a container query. */
    fit?: 'contain' | 'fill' | 'banner';
    anchor?: FitAnchor;
    crop?: CropWindow;
    priority?: boolean;
    /** Opacity of the still on a dark surface, where a component dims its canvas. */
    darkOpacity?: number;
  } = $props();

  const uid = $props.id();
  const server = typeof document === 'undefined';
  const hydrated = server ? undefined : serverPainted(uid);

  const key = $derived(
    [id ?? '', palette ?? '', surface ?? '', assetBaseUrl ?? '', sizeHint !== undefined && sizeHint <= SMALL_STILL_CSS_EDGE ? 'small' : 'full'].join('|'),
  );
  const surfaces = $derived<Surface[]>(surface ? [surface] : ['light', 'dark']);

  /** An `<img>` that failed has nothing to show, so the canvas draws instead. */
  let failed = $state(false);
  /** A canvas frame has replaced the still; see `PaintedStill.release`. */
  let released = $state(false);

  const painted = $derived.by((): Painted => {
    if (!eligible || !id || failed) return NOTHING;
    if (!server) return hydrated && hydrated.key === key && (hydrated.kind !== 'glyph' || icon) ? hydrated : NOTHING;
    const stills = surfaces.map((each) => stillSource({ id, palette, surface: each, assetBaseUrl, sizeHint }));
    if (stills.every((still) => still !== undefined)) return { kind: 'still', key, stills };
    return icon ? { kind: 'glyph', key, stills: [] } : NOTHING;
  });
  const visible = $derived(painted.kind !== 'none' && !released);
  /** Both surfaces are in the markup and CSS shows one. */
  const paired = $derived(!surface);

  /**
   * The still on screen, for `MountOptions.paintedStill`; nothing once it has
   * been released. Reactive on the still existing, not on its release, which
   * would otherwise rebuild the player that released it.
   */
  export function onScreen(): PaintedStill | undefined {
    const kind = painted.kind;
    if (kind === 'none' || untrack(() => released)) return undefined;
    return { kind, release: () => (released = true) };
  }

  $effect(() => {
    if (visible && paired) return pinHostSurface();
  });

  // A listener rather than an `onerror` attribute: the server would otherwise
  // write an inline handler to catch errors before hydration, which a strict
  // content security policy refuses.
  $effect(() => {
    if (!visible) return;
    const images = Array.from(document.querySelectorAll<HTMLImageElement>(`[data-nwc-still="${uid}"] img`));
    const fail = () => (failed = true);
    // One that failed before this ran; the hidden surface has no box and has not been asked for.
    if (images.some((img) => img.getClientRects().length > 0 && img.complete && img.naturalWidth === 0)) fail();
    for (const img of images) img.addEventListener('error', fail);
    return () => {
      for (const img of images) img.removeEventListener('error', fail);
    };
  });

  /** The plain glyph, stretched under `fill` as the canvas draws it. */
  function glyph(source: IconArtworkSource, ground: Surface): string {
    const svg = iconSvg(source.icon, ground);
    return fit === 'fill' ? svg.replace('<svg ', '<svg preserveAspectRatio="none" ') : svg;
  }

  /** Places the whole image so that only the crop window lies inside the fit box. */
  function cropStyle(window: CropWindow): string {
    return `width:${100 / window.width}%;height:${100 / window.height}%;left:${(-window.x / window.width) * 100}%;top:${(-window.y / window.height) * 100}%`;
  }
</script>

{#snippet picture(still: StillSource)}
  <picture>
    {#if still.avif}<source type="image/avif" srcset={still.avif} />{/if}
    <!-- `loading` leads: set after `src`, a lazy image has already started to load in some browsers. -->
    <img
      loading={priority && !paired ? 'eager' : 'lazy'}
      decoding={priority ? 'sync' : 'async'}
      fetchpriority={priority ? 'high' : undefined}
      src={still.webp}
      width={still.width}
      height={still.height}
      alt=""
      draggable="false"
      style={crop ? cropStyle(crop) : undefined}
    />
  </picture>
{/snippet}

{#if visible}
  {#if painted.kind === 'glyph' && icon}
    {#each surfaces as ground (ground)}
      <span
        class={['nwc-still', paired && `nwc-still--${ground}`]}
        data-nwc-still={uid}
        data-nwc-kind="glyph"
        data-nwc-key={key}
      >{@html glyph(icon, ground)}</span>
    {/each}
  {:else}
    {#each painted.stills as still (still.surface)}
      <span
        class={[
          'nwc-still',
          `nwc-still--${fit}`,
          anchor === 'bottom-left' && 'nwc-still--bottom-left',
          crop && 'nwc-still--crop',
          paired && `nwc-still--${still.surface}`,
        ]}
        data-nwc-still={uid}
        data-nwc-kind="still"
        data-nwc-key={key}
        data-nwc-variant={still.surface}
        style:opacity={still.surface === 'dark' ? darkOpacity : undefined}
      >
        {#if crop}
          <span class="nwc-still-box" style:--nwc-aspect={still.width / still.height}>{@render picture(still)}</span>
        {:else}
          {@render picture(still)}
        {/if}
      </span>
    {/each}
  {/if}
{/if}

<style>
  .nwc-still {
    position: absolute;
    inset: 0;
    display: block;
    pointer-events: none;
    user-select: none;
  }
  picture {
    display: contents;
  }
  img {
    position: absolute;
    inset: 0;
    display: block;
    width: 100%;
    height: 100%;
    max-width: none;
    object-fit: contain;
    object-position: center;
  }
  .nwc-still--fill img {
    object-fit: fill;
  }
  .nwc-still--bottom-left img {
    object-position: left bottom;
  }
  /* `bannerFit`: a host at or past 2.4:1 fills, a taller one contains. */
  .nwc-still--banner {
    container-type: size;
  }
  @container (min-aspect-ratio: 12 / 5) {
    .nwc-still--banner img {
      object-fit: fill;
    }
  }
  .nwc-still :global(svg) {
    display: block;
    width: 100%;
    height: 100%;
  }

  /*
   * A crop shows a window of the painting stretched over the fit box, as the
   * canvas draws it. `object-fit` cannot crop, so the fit box is an element:
   * the frame under `fill`, else the largest box of the artwork's aspect that
   * fits, in container units.
   */
  .nwc-still--crop {
    container-type: size;
  }
  .nwc-still-box {
    position: absolute;
    inset: 0;
    display: block;
    overflow: hidden;
  }
  .nwc-still--contain .nwc-still-box,
  .nwc-still--banner .nwc-still-box {
    width: min(100cqw, calc(100cqh * var(--nwc-aspect)));
    height: min(100cqh, calc(100cqw / var(--nwc-aspect)));
    margin: auto;
  }
  .nwc-still--bottom-left .nwc-still-box {
    inset: auto auto 0 0;
    margin: 0;
  }
  .nwc-still-box img {
    inset: auto;
    object-fit: fill;
  }

  /*
   * Which surface shows, in `hostSurface`'s order: a `.dark` or `.light`
   * class on <html>, then the system preference. CSS cannot read a computed
   * `color-scheme`, which sits between the two; `data-nwc-surface` on <html>
   * (see `pinHostSurface`) carries the exact answer and overrides both.
   *
   * The variant not shown has no box, and a lazy image with no box is never
   * fetched, which is why a pair is always `loading="lazy"`.
   */
  .nwc-still--dark {
    display: none;
  }
  :global(:root.dark:not([data-nwc-surface])) .nwc-still--dark {
    display: block;
  }
  :global(:root.dark:not([data-nwc-surface])) .nwc-still--light {
    display: none;
  }
  @media (prefers-color-scheme: dark) {
    :global(:root:not(.light):not(.dark):not([data-nwc-surface])) .nwc-still--dark {
      display: block;
    }
    :global(:root:not(.light):not(.dark):not([data-nwc-surface])) .nwc-still--light {
      display: none;
    }
  }
  :global(:root[data-nwc-surface='dark']) .nwc-still--dark {
    display: block;
  }
  :global(:root[data-nwc-surface='dark']) .nwc-still--light {
    display: none;
  }

  /* `setPresentation('off')` writes this; a host can write it before first paint. */
  :global(:root[data-nwc-presentation='off']) .nwc-still {
    display: none !important;
  }
</style>
