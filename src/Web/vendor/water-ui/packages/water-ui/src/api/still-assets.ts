import { ARTWORK_ASPECT, type ArtworkId, type PaletteId, type Surface } from '../types';
import { defaultPaletteFor, sourcePalette } from './palette-defaults';
import { paletteKey } from './scenes';

/**
 * The finished stills, as URLs known without awaiting anything, for markup
 * the server renders: an `<img>` the browser paints from the HTML alone,
 * before any script has run.
 *
 * `bundled-assets.ts` holds the same URLs behind a dynamic import, which a
 * server render cannot wait on. This map is built only in a server build
 * (`import.meta.env.SSR`): in a client build the branch is dead and the
 * imports behind it are dropped, so the client bundle does not grow by a
 * key. A hydrating client reads the URLs back from the markup instead (see
 * `Still.svelte`).
 */
const bundled: Record<string, string> | undefined = import.meta.env.SSR
  ? (import.meta.glob('../../assets/*/*/final-*.{avif,webp}', {
      query: '?url&no-inline',
      import: 'default',
      eager: true,
    }) as Record<string, string>)
  : undefined;

/** Long edge of the two finals, in image pixels. */
export const STILL_EDGE = 512;
export const SMALL_STILL_IMAGE_EDGE = 128;

/**
 * The longest edge, in CSS pixels, a still is shown at and still served the
 * 128 px final: at twice the pixel density it is not enlarged. The same cut
 * `stillVariant` makes on device pixels once the canvas is measured.
 */
export const SMALL_STILL_CSS_EDGE = 64;

/** One finished still: what an `<img>`, or a `<picture>` around it, needs. */
export interface StillSource {
  surface: Surface;
  /** The 512 px final as AVIF; absent for the 128 px final, which ships as WebP only. */
  avif?: string;
  webp: string;
  /** The image's own pixel size, for `width` and `height`. */
  width: number;
  height: number;
}

export interface StillRequest {
  /** An artwork id, or `lucide-<name>` for a baked icon. */
  id: ArtworkId | string;
  palette?: PaletteId;
  surface: Surface;
  /** As `AssetOptions.assetBaseUrl`: the URLs are then built rather than looked up, on the server and the client alike. */
  assetBaseUrl?: string;
  /** The long edge the artwork is shown at, in CSS px; at {@link SMALL_STILL_CSS_EDGE} or under, the 128 px final. */
  sizeHint?: number;
}

function trimTrailingSlashes(url: string): string {
  let end = url.length;
  while (end > 0 && url[end - 1] === '/') end--;
  return url.slice(0, end);
}

/** The pixel size of a final whose long edge is `edge`. */
export function stillDimensions(id: ArtworkId | string, edge: number = STILL_EDGE): { width: number; height: number } {
  const aspect = (ARTWORK_ASPECT as Record<string, number>)[id] ?? 1;
  return aspect >= 1
    ? { width: edge, height: Math.max(1, Math.round(edge / aspect)) }
    : { width: Math.max(1, Math.round(edge * aspect)), height: edge };
}

function bundledStill(request: StillRequest, file: string): string | undefined {
  if (!bundled) return undefined;
  const exact = `../../assets/${request.id}/${paletteKey(sourcePalette(request.id, request.palette), request.surface)}/${file}`;
  // One set ships per artwork; another palette falls back to it, as `bundledUrl` does.
  return bundled[exact] ?? bundled[`../../assets/${request.id}/${paletteKey(defaultPaletteFor(request.id), request.surface)}/${file}`];
}

/**
 * The finished still of an artwork on one surface, resolved synchronously.
 *
 * With an `assetBaseUrl` the URLs are built and trusted, anywhere. Without
 * one they are the bundled files, which only a server build can name:
 * `undefined` on the client, and for a source with no baked still (an icon
 * outside the bake manifest).
 */
export function stillSource(request: StillRequest): StillSource | undefined {
  const small = request.sizeHint !== undefined && request.sizeHint <= SMALL_STILL_CSS_EDGE;
  const dimensions = stillDimensions(request.id, small ? SMALL_STILL_IMAGE_EDGE : STILL_EDGE);
  const name = small ? 'final-128' : 'final-512';
  if (request.assetBaseUrl) {
    const base = `${trimTrailingSlashes(request.assetBaseUrl)}/${request.id}/${paletteKey(sourcePalette(request.id, request.palette), request.surface)}`;
    return { surface: request.surface, avif: small ? undefined : `${base}/${name}.avif`, webp: `${base}/${name}.webp`, ...dimensions };
  }
  const webp = bundledStill(request, `${name}.webp`);
  if (!webp) return undefined;
  return { surface: request.surface, avif: small ? undefined : bundledStill(request, `${name}.avif`), webp, ...dimensions };
}

/** The attributes of one `<link rel="preload">`. */
export interface StillPreloadLink {
  rel: 'preload';
  as: 'image';
  href: string;
  type: 'image/avif' | 'image/webp';
  fetchpriority: 'high';
  /** Set when the surface was not given: one link per colour scheme. */
  media?: string;
}

/**
 * `<link rel="preload">` attributes for an artwork's still, for a host to
 * put in the document head so the fetch starts before the `<img>` is parsed.
 *
 * One link per surface, each the AVIF where one ships: a browser that cannot
 * decode the `type` skips the link and fetches the WebP when it reaches the
 * `<img>`. Without a `surface` the two links carry `prefers-color-scheme`
 * media, which is the system preference and not a `.dark` class on `<html>`:
 * a host whose theme can differ from the system's should pass `surface`, or
 * it preloads a file it does not show. Resolve it where {@link stillSource}
 * can (on the server, or with an `assetBaseUrl`) and carry the result to the
 * client as data, so both render the same head.
 */
export function stillPreload(request: Omit<StillRequest, 'surface'> & { surface?: Surface }): StillPreloadLink[] {
  const surfaces: Surface[] = request.surface ? [request.surface] : ['light', 'dark'];
  const links: StillPreloadLink[] = [];
  for (const surface of surfaces) {
    const still = stillSource({ ...request, surface });
    if (!still) continue;
    links.push({
      rel: 'preload',
      as: 'image',
      href: still.avif ?? still.webp,
      type: still.avif ? 'image/avif' : 'image/webp',
      fetchpriority: 'high',
      ...(request.surface ? {} : { media: `(prefers-color-scheme: ${surface})` }),
    });
  }
  return links;
}
