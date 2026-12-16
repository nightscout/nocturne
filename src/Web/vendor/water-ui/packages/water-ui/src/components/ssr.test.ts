import { svelte } from '@sveltejs/vite-plugin-svelte';
import type { Component, ComponentProps } from 'svelte';
import { type ViteDevServer, createServer } from 'vite';
import { afterAll, afterEach, beforeAll, describe, expect, it } from 'vitest';

/**
 * What the components put in a server's HTML, rendered as a server renders
 * them: through Vite's own SSR pipeline (`import.meta.env.SSR`, the asset
 * globs, the Svelte compiler in server mode) rather than this runner's.
 */
let vite: ViteDevServer;
let lib: typeof import('../index');
let render: typeof import('svelte/server').render;

beforeAll(async () => {
  vite = await createServer({
    configFile: false,
    root: process.cwd(),
    appType: 'custom',
    logLevel: 'error',
    server: { middlewareMode: true, ws: false, hmr: false, watch: null },
    optimizeDeps: { noDiscovery: true },
    plugins: [svelte({ configFile: false, compilerOptions: { runes: true } })],
  });
  lib = (await vite.ssrLoadModule('/src/index.ts')) as typeof import('../index');
  ({ render } = (await vite.ssrLoadModule('svelte/server')) as typeof import('svelte/server'));
}, 60_000);

afterAll(() => vite?.close());
afterEach(() => lib.setPresentation('animated'));

/** Vite's dev server names a bundled file by its path and this query; a build names it by its hash. */
const DEV_QUERY = /\?no-inline/g;

/** Any component; its props are inferred from it. */
function html<C extends Component<any>>(component: C, props: ComponentProps<C>): string {
  return render(component as Component<Record<string, unknown>>, { props }).body.replace(DEV_QUERY, '');
}

function preload(...args: Parameters<typeof lib.stillPreload>) {
  return lib.stillPreload(...args).map((link) => ({ ...link, href: link.href.replace(DEV_QUERY, '') }));
}

const STILL = /<span class="nwc-still(?![-\w]*box)[^>]*>(?:(?!<span class="nwc-still(?![-\w]*box)).)*?(?:<\/picture>|<\/svg>)/gs;

/** The server-rendered stills in `markup`: one per surface. */
function stills(markup: string) {
  return Array.from(markup.matchAll(STILL), ([element]) => {
    const attribute = (tag: string, name: string) => element.match(new RegExp(`<${tag}\\b[^>]*?\\s${name}="([^"]*)"`))?.[1];
    return {
      element,
      classes: (attribute('span', 'class') ?? '').split(/\s+/).filter((name) => name.startsWith('nwc-')),
      kind: attribute('span', 'data-nwc-kind'),
      variant: attribute('span', 'data-nwc-variant'),
      avif: attribute('source', 'srcset'),
      avifType: attribute('source', 'type'),
      src: attribute('img', 'src'),
      width: attribute('img', 'width'),
      height: attribute('img', 'height'),
      loading: attribute('img', 'loading'),
      decoding: attribute('img', 'decoding'),
      fetchpriority: attribute('img', 'fetchpriority'),
      style: attribute('img', 'style'),
    };
  });
}

const Rocket = { name: 'rocket', icon: [['path', { d: 'M4 4h16' }]] } as const;
const Unbaked = { name: 'not-in-the-bake-manifest', icon: [['path', { d: 'M4 4h16' }]] } as const;

describe('Artwork on the server', () => {
  it('renders the still for both surfaces, each a picture of the AVIF over the WebP, before the canvas', () => {
    const markup = html(lib.Artwork, { artwork: 'heart' });
    const [light, dark, ...rest] = stills(markup);

    expect(rest).toEqual([]);
    expect(light).toMatchObject({
      kind: 'still',
      variant: 'light',
      avifType: 'image/avif',
      avif: '/assets/heart/ember/final-512.avif',
      src: '/assets/heart/ember/final-512.webp',
      width: '512',
      height: '512',
    });
    expect(dark).toMatchObject({
      variant: 'dark',
      avif: '/assets/heart/ember_dark/final-512.avif',
      src: '/assets/heart/ember_dark/final-512.webp',
    });
    expect(light.classes).toEqual(['nwc-still', 'nwc-still--contain', 'nwc-still--light']);
    expect(dark.classes).toEqual(['nwc-still', 'nwc-still--contain', 'nwc-still--dark']);
    expect(markup.indexOf('<canvas')).toBeGreaterThan(markup.lastIndexOf('</picture>'));
    expect(markup).toMatch(/<img[^>]*\salt=""/);
    // Nothing the browser must run a script to act on.
    expect(markup).not.toMatch(/\son[a-z]+=/);
  });

  it('loads a pair lazily, so the surface CSS hides is never fetched', () => {
    for (const still of stills(html(lib.Artwork, { artwork: 'heart' }))) {
      expect(still).toMatchObject({ loading: 'lazy', decoding: 'async', fetchpriority: undefined });
    }
    // Eager, the hidden one would be fetched too: a pair only raises its priority.
    for (const still of stills(html(lib.Artwork, { artwork: 'heart', priority: true }))) {
      expect(still).toMatchObject({ loading: 'lazy', decoding: 'sync', fetchpriority: 'high' });
    }
  });

  it('renders the one surface it is told, eagerly and at high priority when it is the priority', () => {
    const [only, ...rest] = stills(html(lib.Artwork, { artwork: 'heart', surface: 'dark', priority: true }));

    expect(rest).toEqual([]);
    expect(only).toMatchObject({
      src: '/assets/heart/ember_dark/final-512.webp',
      loading: 'eager',
      decoding: 'sync',
      fetchpriority: 'high',
    });
    expect(only.classes).toEqual(['nwc-still', 'nwc-still--contain']);
    expect(stills(html(lib.Artwork, { artwork: 'heart', surface: 'light' }))[0]).toMatchObject({ loading: 'lazy', fetchpriority: undefined });
  });

  it('sets the dimensions of the file, so the image has its aspect before it loads', () => {
    expect(stills(html(lib.Artwork, { artwork: 'moonlit-shoreline' }))[0]).toMatchObject({ width: '512', height: '288' });
    expect(stills(html(lib.Artwork, { artwork: 'selection-edge' }))[0]).toMatchObject({ width: '85', height: '512' });
  });

  it('serves the 128 px file, which has no AVIF, to an artwork shown at 64 px or under', () => {
    expect(stills(html(lib.Artwork, { artwork: 'heart', sizeHint: 64 }))[0]).toMatchObject({
      src: '/assets/heart/ember/final-128.webp',
      avif: undefined,
      width: '128',
      height: '128',
    });
    expect(stills(html(lib.Artwork, { artwork: 'heart', sizeHint: 65 }))[0]).toMatchObject({ src: '/assets/heart/ember/final-512.webp' });
  });

  it('honours the palette, falling back to the one the artwork is baked in', () => {
    expect(stills(html(lib.Artwork, { artwork: 'heart', palette: 'ember' }))[0].src).toBe('/assets/heart/ember/final-512.webp');
    expect(stills(html(lib.Artwork, { artwork: 'heart', palette: 'moss' }))[0].src).toBe('/assets/heart/ember/final-512.webp');
  });

  it('builds the URLs from an asset base', () => {
    const [light, dark] = stills(html(lib.Artwork, { artwork: 'heart', palette: 'moss', assetBaseUrl: 'https://cdn.example/art/' }));

    expect(light).toMatchObject({
      avif: 'https://cdn.example/art/heart/moss/final-512.avif',
      src: 'https://cdn.example/art/heart/moss/final-512.webp',
    });
    expect(dark.src).toBe('https://cdn.example/art/heart/moss_dark/final-512.webp');
  });

  it('fits the image as the canvas is fitted', () => {
    expect(stills(html(lib.Artwork, { artwork: 'heart', fit: 'fill' }))[0].classes).toContain('nwc-still--fill');
    expect(stills(html(lib.Artwork, { artwork: 'heart' }))[0].style).toBeUndefined();
  });

  it('shows a crop window by placing the whole image around a box of the fit', () => {
    const markup = html(lib.Artwork, { artwork: 'moonlit-shoreline', crop: { x: 0.25, y: 0.5, width: 0.5, height: 0.25 } });
    const [still] = stills(markup);

    expect(still.classes).toContain('nwc-still--crop');
    expect(still.element).toMatch(/<span class="nwc-still-box[^"]*" style="--nwc-aspect: 1\.7+;?">/);
    expect(still.style).toBe('width:200%;height:400%;left:-50%;top:-200%');
  });

  it('keeps the frame, its position and the host class', () => {
    const markup = html(lib.Artwork, { artwork: 'heart', position: 'absolute', class: 'size-16' });

    expect(markup).toMatch(/<div class="nwc-frame size-16[^"]*nwc-absolute[^"]*" aria-hidden="true" role="presentation">/);
  });

  it('renders no still where the first thing shown is a blank sheet', () => {
    for (const props of [
      { artwork: 'heart', mode: 'live' },
      { artwork: 'heart', mode: 'baked' },
      { artwork: 'heart', autoplay: 'never', seed: 9 },
      { artwork: 'heart', autoplay: 'never', intensity: 0.4 },
    ] as const) {
      const markup = html(lib.Artwork, props);
      expect(stills(markup)).toEqual([]);
      expect(markup).toContain('<canvas');
    }
  });

  it('renders the still for a host that drives the player, and for a releasing one on its own seed', () => {
    expect(stills(html(lib.Artwork, { artwork: 'heart', autoplay: 'never' }))).toHaveLength(2);
    expect(stills(html(lib.Artwork, { artwork: 'heart', seed: 9 }))).toHaveLength(2);
    expect(stills(html(lib.Artwork, { artwork: 'heart', mode: 'static', autoplay: 'never', seed: 9 }))).toHaveLength(2);
  });

  it('renders the baked still of an icon in the bake manifest', () => {
    const [light, dark] = stills(html(lib.Artwork, { icon: Rocket as never }));

    expect(light).toMatchObject({ kind: 'still', src: '/assets/lucide-rocket/ember/final-512.webp' });
    expect(dark.src).toBe('/assets/lucide-rocket/ember_dark/final-512.webp');
  });

  it('renders the plain glyph of an icon with no baked still, stroked for each surface', () => {
    const markup = html(lib.Artwork, { icon: Unbaked as never });
    const [light, dark, ...rest] = stills(markup);

    expect(rest).toEqual([]);
    expect(light).toMatchObject({ kind: 'glyph', src: undefined });
    expect(light.classes).toEqual(['nwc-still', 'nwc-still--light']);
    expect(light.element).toContain(`stroke="${lib.iconSvg(Unbaked.icon as never, 'light').match(/stroke="([^"]+)"/)![1]}"`);
    expect(dark.classes).toEqual(['nwc-still', 'nwc-still--dark']);
    expect(dark.element).toContain('<path d="M4 4h16"/>');
    expect(markup).not.toContain('<img');
    expect(stills(html(lib.Artwork, { icon: Unbaked as never, surface: 'dark' }))).toHaveLength(1);
  });

  it('renders the still whatever the mode under the still presentation, and nothing but the glyph under off', () => {
    lib.setPresentation('still');
    expect(stills(html(lib.Artwork, { artwork: 'heart', mode: 'live' }))).toHaveLength(2);

    lib.setPresentation('off');
    expect(html(lib.Artwork, { artwork: 'heart' })).not.toContain('<img');
    const icon = html(lib.Artwork, { icon: Rocket as never });
    expect(icon).toContain('nwc-plain-icon');
    expect(icon).not.toContain('<img');
  });

  it('renders nothing for an artwork with no baked still', () => {
    const markup = html(lib.Artwork, { artwork: 'not-an-artwork' as never });

    expect(stills(markup)).toEqual([]);
    expect(markup).toContain('<canvas');
  });
});

describe('ArtworkHero on the server', () => {
  it('renders the still at high priority and cuts the text wrap from it, so hydration moves nothing', () => {
    const markup = html(lib.ArtworkHero, { artwork: 'moonlit-shoreline', surface: 'light', priority: true, size: 320 });
    const [still] = stills(markup);

    expect(still).toMatchObject({ src: '/assets/moonlit-shoreline/moonlight/final-512.webp', loading: 'eager', fetchpriority: 'high' });
    expect(markup).toContain('--nwc-hero-shape: url(&quot;/assets/moonlit-shoreline/moonlight/final-512.webp&quot;)');
    expect(markup).toContain('data-nwc-shape="/assets/moonlit-shoreline/moonlight/final-512.webp"');
    expect(markup).toContain('--nwc-hero-height: 180px');
  });

  it('takes the small file only for a hero that small', () => {
    expect(stills(html(lib.ArtworkHero, { artwork: 'heart', size: 48 }))[0].src).toBe('/assets/heart/ember/final-128.webp');
    expect(stills(html(lib.ArtworkHero, { artwork: 'heart' }))[0].src).toBe('/assets/heart/ember/final-512.webp');
  });
});

describe('the accents on the server', () => {
  it('render their still only while active', () => {
    expect(stills(html(lib.PaintedUnderline, {}))).toEqual([]);
    expect(stills(html(lib.SelectionEdge, {}))).toEqual([]);

    const [underline] = stills(html(lib.PaintedUnderline, { active: true }));
    expect(underline).toMatchObject({ src: '/assets/tab-underline/ember/final-512.webp', width: '512', height: '64' });
    expect(underline.classes).toContain('nwc-still--contain');

    const [edge] = stills(html(lib.SelectionEdge, { active: true, surface: 'dark' }));
    expect(edge.src).toBe('/assets/selection-edge/water_dark/final-512.webp');
    expect(edge.classes).toContain('nwc-still--fill');
  });

  it('render the confirmation wash with the banner fit, from the corner, dimmed on a dark surface', () => {
    const [light, dark] = stills(html(lib.ConfirmationBackground, {}));

    expect(light.classes).toEqual(['nwc-still', 'nwc-still--banner', 'nwc-still--bottom-left', 'nwc-still--light']);
    expect(light.element).not.toContain('opacity');
    expect(dark.element).toMatch(/style="opacity: 0\.45;?"/);
    expect(stills(html(lib.ConfirmationBackground, { fit: 'fill' }))[0].classes).toContain('nwc-still--fill');
  });
});

describe('components with no still to render', () => {
  it('render their box and canvas alone', () => {
    for (const markup of [
      html(lib.AvatarWash, { name: 'Sam Okafor' }),
      html(lib.ReportHeaderWash, { name: 'Sam Okafor' }),
    ]) {
      expect(markup).toContain('<canvas');
      expect(markup).not.toContain('<img');
      expect(markup).not.toContain('nwc-still');
    }
    expect(html(lib.AvatarWash, { name: 'Sam Okafor', size: 40 })).toContain('width: 40px; height: 40px');
  });
});

describe('stillPreload', () => {
  it('names the AVIF of the one surface it is given', () => {
    expect(preload({ id: 'heart', surface: 'dark' })).toEqual([
      { rel: 'preload', as: 'image', href: '/assets/heart/ember_dark/final-512.avif', type: 'image/avif', fetchpriority: 'high' },
    ]);
  });

  it('names both surfaces by colour scheme when it is not told, and the WebP of the small file', () => {
    expect(preload({ id: 'heart', sizeHint: 32 })).toEqual([
      { rel: 'preload', as: 'image', href: '/assets/heart/ember/final-128.webp', type: 'image/webp', fetchpriority: 'high', media: '(prefers-color-scheme: light)' },
      { rel: 'preload', as: 'image', href: '/assets/heart/ember_dark/final-128.webp', type: 'image/webp', fetchpriority: 'high', media: '(prefers-color-scheme: dark)' },
    ]);
  });

  it('has nothing for a source with no still', () => {
    expect(preload({ id: 'lucide-not-in-the-bake-manifest' })).toEqual([]);
  });
});
