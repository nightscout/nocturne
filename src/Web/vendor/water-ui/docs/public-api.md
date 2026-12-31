# Public API

Everything is exported from `water-ui` (`packages/water-ui/src/index.ts`).
The public surface is plain TypeScript; the Svelte components are thin wrappers
over it.

## `createArtworkPlayer`

The core entry point (`src/api/playback.ts`). Builds a player that draws one
artwork to a canvas, choosing the best backend it can.

```ts
const player = createArtworkPlayer(
  canvas,
  { id: 'crescent-moon', palette: 'moonlight', seed: 42, intensity: 0.7, surface: 'dark' },
  { durationMs: 3000, mode: 'auto', motion: 'auto', autoplay: 'once', width: 256, height: 256, dpr: window.devicePixelRatio },
);
```

The second argument is a `SceneSource`: an `ArtworkRef` (`{ id, palette?, seed?,
intensity?, surface?, detail? }`) that the engine expands via `catalogueScene`,
an `IconRef` (`{ icon, name, hints?, ... }`) whose element list `iconScene`
authors into a `lucide-<name>` scene (see Icon sources below), or
`{ sceneJson }` / a JSON string holding a versioned scene document (only the
`version` field is checked here; the engine validates the rest).

`surface: 'light' | 'dark'` is the page background the artwork sits on. `dark`
keeps the chosen palette and switches the scene to luminous compositing
(`Background::TransparentOnDark`); it does **not** select the `<palette>_dark`
palettes, which are subtractive variants for hosts that composite over a dark
ground themselves.

### `durationMs` and `tail`

`durationMs` (default `DEFAULT_DURATION_MS` = 3000) is the whole wall-clock
length of the reveal. `tail` (default `DEFAULT_TAIL` = 0.8) is the **share of
that wall clock spent setting into the page** after the brushwork finishes:
`tail = 0.8` at `durationMs = 3000` means 600 ms of brushwork then 2400 ms of
settling. In live mode it maps to the engine's `Reveal` curve as
`paintWallFraction = 1 - tail`, and in baked mode the strip is already baked at
wall-clock spacing, so the tail plays straight through the strip's settling
frames. `tail` used to mean a share of simulation ticks, and for baked reveals
a hold on the finished frame; both are gone.

`checkpointBudgetBytes` (live only) is the GPU memory the instance may spend on
seek checkpoints. Absent keeps the engine's 48 MB default, except on a
`releaseAfterFinish` player, which nothing can seek once it has let go and so
keeps none; `0` leaves it no checkpoint, so a backwards `seek` reloads the
scene and replays from the start rather than restoring a nearer state. A player nothing ever seeks - every drop outside a seeking
scrubber - should pass it.

### Player methods and state

```ts
player.play(); player.pause(); player.reset(); player.seekTo(0.5); player.finishImmediately();
player.resize(width, height, dpr);
const png = await player.exportPng(512, 512);            // live only
const { strip, manifest } = await player.exportStrip(12, 256);  // live only
player.dispose();
```

Use `seekTo(progress)` for interaction-driven progress. Requests coalesce to the latest target;
live checkpoint replay advances in bounded slices through the shared frame budget. Baked frames
seek directly. `state.seeking` is true from `seekTo` until its latest target is presented, and
always false for a static player. `play()` while seeking waits for that target, then continues
the reveal. `pause()` cancels that continuation;
`reset()`, immediate `seek()`, and `finishImmediately()` replace pending work. Immediate `seek()`
is for authoring and export code that needs the simulation at the target before returning.

`state` is a snapshot (`mode`, `motion`, `playing`, `finished`, `seeking`,
`progress`, `error`, `fallbackReason`); it is never pushed per frame. Events:

| Event | Payload | Fires |
|---|---|---|
| `ready` | - | a backend is drawing |
| `finished` | - | the reveal completed |
| `fallback` | `{ from, error }` | a backend failed; a lower one took over |
| `error` | `WatercolourError` (typed `code`) | nothing could draw |
| `statechange` | - | any state change |

`onProgress(progress, seeking)` in `PlayerOptions` runs after each presented
live or baked frame. `progress` is that frame's, and `seeking` is
`state.seeking` as of it: false on the frame that shows the latest `seekTo`
target. It does not fire for an unavailable swapchain frame or for a static
player. A callback may dispose its player or seek it again. `Artwork` passes
its `onprogress` prop through.

`player.ready` resolves once a backend is drawing. A player whose canvas is in
the document does not start until the canvas is within 200 px of the viewport
(`NEAR_VIEWPORT_MARGIN`), so for one below the fold `ready` waits for the
scroll; a canvas outside the document, or a page without
`IntersectionObserver`, starts at once. `player.canvas` is the
current element, which differs from the one passed in only after a live-to-baked
fallback (a WebGPU canvas can never give a 2D context, so the element is
replaced in place).

## Generated blooms

`bloomScene(module, width, height, { colour, seed?, slope?, dpr? })` authors the
glucose tile's three spreading charges. `colour` is an encoded RGB triple in
`0..1`; `slope` is clamped to `-1..1`. Width and height are CSS pixels. The
simulation grid is capped at 320 while the output follows the measured tile.
Play it with `blendTicks: true`, which presents the bloom's growth between
simulated ticks.

`mountPlayer(frame, canvas, { scene, fit: 'fill', blendTicks: true, onReady,
onStateChange, onProgress, ... })` gives generated scenes the component resize
and presentation lifecycle; the options name its source (`artwork`, `icon` or
`scene`) and carry its callbacks. Its `scene(module, width, height, dpr)`
factory receives the measured box. Finished canvases stretch for small resizes
and repaint after a large resize settles. Presentation changes rebuild the
player; a finished reveal does not replay. `onStateChange` also reports `none`,
which has no `ready` event. `crop` may be a function of the measured box, for a
`scene` authored to match it.

Under the `still` presentation a `scene` mounted this way draws nothing and
settles on `none`: `liveStill` (a player option) defaults to false for a
`scene`, so a decorative wash never boots the engine for one frame. The glucose
tile's host keeps its flat range fill there; pass `liveStill: true` for a
scene that must show its finished frame.

## Generated report wash

`reportWashScene(module, width, height, { seed?, surface?, dpr? })` paints a
report header's wash in the `moonlight` palette's base wash: one loose wash laid
wet into wet in five or six overlapping horizontal passes from the left, over
nearly the full height and 70-85% of the width. The brush runs out toward the
right, water dropped back into the drying edge blooms it, and it dries to a hard
line where it stops; a few heavier drops pool along the bottom. The seed sets
its reach, the edge and the passes.

The simulation grid is square and stretched to the painting, so a long strip
painted on a canvas of its own shape would get cells many times wider than they
are tall. A strip longer than 3:1 is instead painted on a 3:1 canvas at the
strip's width, in the band through its middle, and `reportWashCrop(width,
height)` is the window that shows that band. Mount the two together, as
`ReportHeaderWash` does:

```ts
mountPlayer(frame, canvas, {
  scene: (module, width, height, dpr) => reportWashScene(module, width, height, { seed, surface, dpr }),
  crop: reportWashCrop,
  fit: 'fill',
  releaseAfterFinish: true,
});
```

It is live only, with no baked or static fallback: presentation `off` or
`still` paints nothing (a still would boot the engine for one frame), and
reduced motion under `animated` paints the finished wash.

## `detectCapabilities`

`src/api/capabilities.ts`. Probed once per page (cacheable):

```ts
const caps = await detectCapabilities(); // { webgpu, adapter, reducedMotion, offscreenCanvas, reason? }
```

Chrome exposes `navigator.gpu` on machines with no usable adapter, so
`webgpu` and `adapter` are reported separately, with `reason` explaining why
live mode is unavailable when it is.

## Engine host

`src/api/engine-host.ts`. **One WebGPU device per page**, with compiled
pipelines shared by every instance (`GpuEngine::fork`). `release` never tears
the engine down: the compiled pipelines cost more to rebuild than to keep.

```ts
import { getEngineHost, configureEngineHost } from 'water-ui';
const host = getEngineHost();
host.stats();                 // { liveInstances, maxLiveInstances, checkpointBytes, lastStepMs, lastRenderMs, initMs, adapterName }
host.maxLiveInstances = 4;    // or configureEngineHost({ maxLiveInstances })
host.onLost((message) => {}); // device lost; players fall back
```

`configureEngineHost` replaces the page singleton and must be called before the
first artwork mounts. The wasm bindings are loaded through a Vite glob because
`src/wasm/` is gitignored; when they are not built the host reports
`EngineUnavailable` and every player answers with baked/static.

### Booting early (SSR hosts)

Left alone, the engine boots when the first live artwork mounts, after
hydration. The boot is a chain of waits on other processes (the adapter, the
device, the wasm download, the pipeline compile) with almost no main-thread
work, so it can run underneath the page's own loading. Three things move it
there, each optional and each independent of the others:

```ts
// 1. The client entry (SvelteKit: src/hooks.client.ts), at module scope.
import { prewarmEngine } from 'water-ui/prewarm';
void prewarmEngine();
```

```svelte
<!-- 2 and 3. The root layout's head, server-rendered. -->
<script lang="ts">
  import { EARLY_BOOT_SCRIPT, engineWasmUrl } from 'water-ui/prewarm';
</script>

<svelte:head>
  {@html `<script>${EARLY_BOOT_SCRIPT}</` + `script>`}
  {#if engineWasmUrl}
    <link rel="preload" as="fetch" type="application/wasm" crossorigin href={engineWasmUrl} />
  {/if}
</svelte:head>
```

- `prewarmEngine()` is `getEngineHost().warm()` behind an import that carries
  none of the component library. It asks for the adapter, fetches and compiles
  the module, asks for the device and builds the pipelines, overlapped: the
  module loads while the adapter is asked for, and the device is asked for while
  whichever of the two is slower finishes. It touches no DOM, does nothing on
  the server, resolves `false` without a usable GPU and never rejects.
- `EARLY_BOOT_SCRIPT` is a 400-byte inline script that makes the adapter and
  device requests before any module has downloaded. The probe and the host pick
  its result up from `globalThis.__waterUiBoot`. Under a CSP it needs the
  page's nonce (`<script nonce="%sveltekit.nonce%">` in `app.html` instead of
  `svelte:head`).
- The preload hint starts the wasm download with the document. `crossorigin`
  must be there, or the engine's own `fetch` does not reuse the response and
  the file is downloaded twice.

All three open a device, so emit them only where artwork will be live: a host
that restores a `still` or `off` preference calls `setPresentation` before
`prewarmEngine` (which then does nothing) and leaves the script and the hint out
of the head. A browser with `navigator.gpu` and no usable adapter fetches the
module without using it; one without `navigator.gpu` fetches nothing.

`host.warmWhenIdle()` remains for a page whose artwork is incidental and whose
first paint matters more: it starts the same boot at the first idle period.

## Scheduler

`src/api/scheduler.ts`. **One `requestAnimationFrame` loop** for every live or
baked instance on the page. Hidden time is not counted as elapsed, so a reveal
resumes where it paused instead of jumping to the end. Off-screen artworks are
neither stepped nor rendered (`IntersectionObserver`); a stalled frame is
clamped to `MAX_FRAME_SECONDS = 0.25`. Visible, active players rotate first
admission through a shared CPU/GPU frame budget. Tick and render costs are
estimated separately. A skipped player's visible elapsed intervals accumulate;
hidden, offscreen and inactive time does not. The engine retains clock shortfall
while limiting each advance's tick count. A single indivisible call can overrun
its estimate; first admission still runs to prevent starvation.

GPU timestamp queries sample the first eligible operation and then every 16th
eligible operation after the previous readback completes. Tick samples include
batched dab work; render samples include pigment shading. A playing player
reserves the ticks its clock is due this frame, a seek or settle slice its first
tick (the slice then sizes itself to what is left), and a render only when it has
a new tick or an invalidated frame to draw.

```ts
import { getScheduler } from 'water-ui';
getScheduler().stats(); // { frames, averageMs, p95Ms, lastMs } frame-time histogram
```

## Assets

`src/api/assets.ts`. Bundled assets live under `assets/<artwork>/<paletteKey>/<file>`
and are resolved by Vite at build time; `assetBaseUrl` serves them from a
different origin; explicit `assets` URLs override both. Only the default palette
per artwork is bundled, and for `tab-underline` and `wash` also water; a missing palette falls back to it (see
[scene-format.md](scene-format.md)).

```ts
import { assetUrl, defaultPaletteFor, hasBundledAsset } from 'water-ui';
```

`assetUrl`, `assetAvailable`, `hasBundledAsset` and `bundledArtworkIds` are
async. The map of bundled asset URLs is a chunk of its own, imported on the
first resolve that may draw a baked or static asset: a player whose mode is
`live` whatever its assets does not read it unless live fails, and an `off`
presentation never does. `assetUrl` asks for the AVIF of the 512 px final where `createImageBitmap`
decodes a probe AVIF (`imageFormat()`, probed once per page), else the WebP;
every other image ships only as WebP.

## Icon sources

`Artwork` also renders a Lucide icon as a watercolour scene. The `icon` prop
takes an `IconArtworkSource` (`{ icon, name, hints? }`): `icon` is the element
list, `name` becomes the scene id (`lucide-<name>-<palette>-<seed>`), and
`hints` tunes the mapping per field. The icon is painted as ink and wash:
every Lucide stroke as a brush line at about the Lucide stroke width, then a
loose pale underwash flooded over the dry lines along the icon's silhouette,
so closed shapes are outlines and no per-icon
tuning is needed for an icon to read (see
[scene-format.md](scene-format.md#the-icon-request-iconscene) for the hint
fields). It takes precedence over `artwork`. The
host supplies the element list from the vanilla `lucide` package, which is a
**peerDependency** (`>=0.400.0`, ISC) - the library never imports it:

```svelte
<script lang="ts">
  import { Database } from 'lucide';
</script>
<Artwork icon={{ icon: Database, name: 'database' }} />
```

`lucide`'s `IconNode` type matches the library's `IconNode` structurally, so
the import needs no cast. The library ships a built-in tuning table,
`ICON_HINTS` (from `scripts/icon-hints.json`), applied per name before the
element list reaches `iconScene`; `mergeIconHints(name, callerHints)` layers a
caller's hints over it, caller wins per field. The baked `lucide-<name>` sets
are painted by the bake, so they show the mapping they were last baked with
until `bake_catalogue` is re-run.

Icon sources resolve assets like any artwork (baked `lucide-<name>` set when
one exists, default-palette fallback included). When neither WebGPU nor a baked
asset is available, an icon falls to the **plain Lucide SVG** (`iconSvg`) at the
`static` rung instead of the finished PNG - it always resolves, so an icon
never falls to `none`.

## The Svelte components

All components are Svelte 5 runes, decorative (`aria-hidden`, `role="presentation"`),
size their canvas to the container via `ResizeObserver` (DPR capped at 2), create
the player in an effect and dispose it on destroy or when any prop changes.
Every component accepts the `ArtworkOptions` props (`palette`, `seed`,
`intensity`, `durationMs`, `motion`, `quality`, `mode`, `autoplay`), an
optional `surface`, `fit` and `crop` props, an `onready` callback, and `class`.
`Artwork` and `ArtworkHero` also take `priority` and `sizeHint`, which shape the
still a server renders ([Server rendering](#server-rendering)).
A component whose frame has no area (inside `display: none`) creates no player
until the frame first has one, so a hidden artwork neither holds a live slot nor
paints a 1x1 still.

Each artwork has a natural aspect (`ARTWORK_ASPECT` / `artworkAspect(id)`; the
icons and `wash` are square, the scenes and accents keep their authored ratio).
With `fit="contain"` (default) the canvas is the largest box of that aspect
inside the container, centred, and the surrounding area stays transparent;
`fit="fill"` stretches to the container as the components did before aspect
awareness. `crop={{ x, y, width, height }}` selects a normalised source window
inside the painting. The backing canvas remains container-sized; live shading
and paper generation cover only that window. Simulation detail and paper grain
retain the full painting's virtual dimensions. Baked strips and stills select
the same window. `createArtworkPlayer` and `mountPlayer` accept `crop` too.
`fit` may also be a function of the container size -
`ConfirmationBackground` uses that to fill a host 2.4:1 or wider and contain a taller one. `onready`
fires once a backend is drawing; the returned cleanup runs with the player's
disposal.

| Component | Artwork id it renders | Extra props | Notes |
|---|---|---|---|
| `Artwork` | the `artwork` prop, or the `icon` prop (a Lucide element list, takes precedence) | `artwork: ArtworkId`, `icon?: IconArtworkSource`, `assetBaseUrl` | Renders `detailForEdge` from its rendered box's backing long edge (below 64 px small, below 192 px medium, below 320 px large, 320 px and above extraLarge; sim grids 96/160/256/384, the tier's own whatever the canvas size); `surface` defaults from the host theme: a `.dark`/`.light` class on `<html>`, then `<html>`'s computed `color-scheme`, then `prefers-color-scheme`. `releaseAfterFinish` defaults on unless `autoplay="never"`, so a mounted reveal frees its live slot and GPU memory once its last frame is presented; a host that drives the player with `seek` sets `autoplay="never"`. A released artwork resized past 1.5x (or 1/1.5x) repaints, finished, at its new size once the resize settles; a smaller change only rescales. |
| `PaintedUnderline` | `tab-underline` | `active: boolean` | `opacity-0` unless `active`; plays once on activation, then releases its live slot; under the `still` presentation it draws the baked still. A 6px strip along the bottom of a tab. |
| `SelectionEdge` | `selection-edge` | `active: boolean`, `side: 'left' \| 'top'` | A 16px vertical or horizontal edge strip, `fit: 'fill'` by default so the stroke runs the item's full length; plays once on activation, then releases its live slot. |
| `AvatarWash` | `avatar-wash` | `name: string`, `size = 32` | Seed derives from `name` via `seedFromName` unless given. Defaults to `motion: 'reduced'` with `releaseAfterFinish`, so each head paints one frame live once it nears the viewport, spread over a few frames, and releases the engine (the canvas keeps the pixels) - a member list holds dozens of avatars and a live slot per head would exhaust the cap. |
| `ConfirmationBackground` | `confirmation-background` | - | Fills a container 2.4:1 or wider, so its horizontal washes span it; a taller container gets `contain` anchored bottom-left, so the washes are not squashed. On dark surfaces the canvas runs at CSS opacity 0.45 because Luminous alpha saturates. Plays once, then releases its live slot. |
| `ReportHeaderWash` | a wash generated for the box (`reportWashScene`) | `name: string`, `position = 'relative'` | Takes only `name`, `position`, `onready` and `class`. Fills its box; the seed derives from `name` via `seedFromName`, so one name always paints the same wash. Repaints on a theme change; plays once, then releases its live slot. Paints nothing under the `still` presentation. |
| `DropSurface` | a stroke generated for the surface (`fitStroke`, `dropScene`) | see [Paint drops](#paint-drops) | Wraps arbitrary content and paints one brush stroke in its empty space on hover, selection or focus. Live only. |
| `DropGroup` | - | `name?: string` | Hands each `DropSurface` inside it an index and a shared seed, so a run varies by seed. |

```svelte
<Artwork artwork="crescent-moon" palette="moonlight" seed={42} surface="dark" class="size-32" />
<ReportHeaderWash name={page.url.pathname} position="absolute" class="inset-0 opacity-35" />
```

## Server rendering

A component rendered on the server puts its finished still in the HTML as an
image, so the browser paints it with the rest of the page: no script, no
engine, and nothing to wait for but the file. Hydration then leaves that
picture where it is.

### What the server renders

Inside the frame, before the canvas, one element per surface:

```html
<span class="nwc-still nwc-still--contain nwc-still--light" data-nwc-still="s3" data-nwc-kind="still" data-nwc-variant="light">
  <picture>
    <source type="image/avif" srcset="/assets/final-512-….avif" />
    <img loading="lazy" decoding="async" src="/assets/final-512-….webp" width="512" height="512" alt="" draggable="false" />
  </picture>
</span>
<span class="nwc-still nwc-still--contain nwc-still--dark" …>…</span>
<canvas style="visibility: hidden;"></canvas>
```

- **Format.** `<source type>` gives the AVIF to a browser that decodes it and the
  WebP `<img>` to the rest, where the canvas path probes with a script.
- **Size.** The 512 px final, or with `sizeHint` (the long edge shown, in CSS px)
  at 64 or under, the 128 px one, which ships as WebP alone. `ArtworkHero` passes
  its `size`. The server cannot measure the box, so without the hint it is the
  512.
- **Layout.** The image is absolutely positioned over the frame, which the host
  sizes as it always has, so it cannot move anything; `width` and `height` are
  the file's own. `fit` is `object-fit` (`contain` centred, `fill` stretched,
  the confirmation banner's rule as a container query), and a `crop` places the
  whole image around a box of the fit, in container units. It is measured
  against the canvas drawing the same props: the two differ only in how edges
  are resampled.
- **Loading.** `loading="lazy"` and `decoding="async"` by default, as the
  player decodes nothing until its canvas nears the viewport. `priority` marks
  artwork the page opens on: `fetchpriority="high"` and `decoding="sync"`, and
  with a `surface` also `loading="eager"`, which lets the preload scanner find
  it. Lazy, an image in view is fetched once layout has run, a little later.
- **`assetBaseUrl`** builds the URLs as it does for the player; `palette`
  resolves as the asset lookup does, falling back to the set the artwork is
  baked in.

The canvas is rendered hidden and shown when the script first places it:
a visible element moved into its fit box counts as a layout shift, blank or not.

### Light and dark without a script

The player reads the host theme (`hostSurface`), which a server cannot. With
`surface` set, that one still is rendered. Without it both are, and CSS shows
one, in `hostSurface`'s order:

1. a `.dark` or `.light` class on `<html>`,
2. else `prefers-color-scheme`.

The one not shown has no box, and a lazy image with no box is never fetched,
which is why a pair is lazy even with `priority`. CSS cannot read `<html>`'s
computed `color-scheme`, the step `hostSurface` takes between those two, so a
host that themes by `color-scheme` alone should pass `surface` or write
`data-nwc-surface="dark"` on `<html>`, which overrides both rules. Once
scripts run the library keeps that attribute at `hostSurface()` itself
(`pinHostSurface`) while a pair is on screen, so a theme toggle swaps the
still with no player involved. With scripting disabled a browser loads lazy
images eagerly, so that reader downloads both surfaces of a pair.

### Which props render a still

The server renders the still exactly where a player created on a fresh page,
with the engine cold, would draw it as its first frame (`paintsStillFirst`):

| Props | Server output |
|---|---|
| `mode` `auto` (default) or `static`, any `autoplay` | the still |
| a `seed` or `intensity` on a releasing player (the default) | the still, whose seed differs, as while the engine is cold |
| a `seed` or `intensity` with `autoplay="never"` | the box alone: it goes live on its own seed |
| `mode` `live` or `baked` | the box alone: both reveal from a blank sheet |
| an `icon` in the bake manifest | its still (`lucide-<name>`) |
| an `icon` outside it | the plain Lucide glyph as inline SVG, stroked for each surface |
| `still` presentation | the still, whatever the mode or seed |
| `off` presentation | nothing, or the plain glyph for an icon |

| Component | Painted from the server's HTML |
|---|---|
| `Artwork`, `ArtworkHero` | yes, as above. The hero also names its `shape-outside` silhouette on the server, so text is wrapped before hydration and does not move after it. |
| `PaintedUnderline`, `SelectionEdge` | yes, while `active` |
| `ConfirmationBackground` | yes, dimmed on a dark surface as its canvas is |
| `AvatarWash` | no: each name has its own seed, and the bundled still is one seed. Its box is sized by `size`. |
| `ReportHeaderWash`, `DropSurface` | no: the scene is generated for the box, by the engine |

### Hydration and the handover

The client must render what the server did, and has no synchronous name for a
bundled file (the URL map is a chunk of its own, loaded on demand). So it
reads the URLs back from the markup, found by the instance's `$props.id()`,
which is the same on both sides only while hydrating. The client bundle does
not grow by a URL, and a component mounted on the client alone finds nothing
and draws to its canvas as before. A prop change that names another still
(artwork, palette, surface, base URL) drops the server's and returns to the
canvas.

The component hands the element to the player as `paintedStill`
(`PlayerOptions`, `MountOptions`):

| The player resolves | What happens |
|---|---|
| `static` (still-first, reduced motion, no GPU, `mode: 'static'`, the `still` presentation) | Nothing is drawn. No asset lookup, fetch, decode or canvas context; state reads `static`, finished, and `ready` and `finished` fire. The image is the result. |
| still-first, then live, for a host that drives it (`autoplay="never"`) | As `stillUntilReady`: a live instance settles to the finished frame on a hidden canvas, and in the task that canvas replaces the transparent one the image is released and removed. `ready` fires again. |
| live, for a bundled still that is not of the palette asked for (`mode: 'auto'`, where there is a GPU) | The live instance paints the finished frame in that palette on the player's canvas, whoever drives it, and the image is released in the task that presents it. |
| anything else that draws from blank (should not occur for the props above) | The image is released when that backend is ready. |

A painted still makes `mode: 'auto'` still-first whether or not the engine
host is ready: a reveal would have to blank a picture already on screen. So
the default `Artwork` on a server-rendered page shows its still and keeps it,
exactly as it does today when it mounts while the engine is cold. A still of
another palette than the one asked for is the exception, as in the table. An image
that fails to load is dropped and the canvas path takes over.

`setPresentation` writes `data-nwc-presentation` on `<html>`, and `off` hides
the server's stills in CSS. A host that stores the choice on the device can
write the attribute from an inline script in `<head>`, so a still it has
turned off never paints.

### Preloading

`stillPreload({ id, palette?, surface?, assetBaseUrl?, sizeHint? })` returns
the attributes of `<link rel="preload" as="image">` for a still: one link,
the AVIF, when `surface` is given; one per `prefers-color-scheme` otherwise
(the system preference, not the class on `<html>`). Like `stillSource`, which
it is built on, it resolves bundled files only in a server build, so call it
on the server and carry the result to the page as data:

```ts
// +page.server.ts
export const load = () => ({ preload: stillPreload({ id: 'moonlit-shoreline', surface: 'dark' }) });
```

```svelte
<svelte:head>
  {#each data.preload as link (link.href)}<link {...link} />{/each}
</svelte:head>
<ArtworkHero artwork="moonlit-shoreline" surface="dark" priority />
```

The components need Svelte 5.20 or later for `$props.id()`.

## Paint drops

`DropSurface` is the one component that generates artwork rather than rendering a
fixed piece of it. A card, a row or a button shows content; on hover the surface
paints **one gesture** in the space around that content, never over it: a tapered
brush stroke, two or three round drops, one splotch spilling off the top and bottom,
a thin border round the whole card, or a wash round the copy. A button, which is
all label, takes a glaze instead: the one gesture laid over its content. It is
a touch of magic, so it is rare: a surface earns a stroke only when the user points
at it on purpose, there is genuinely empty space beside the copy, and it is a moment
rather than a dense working surface. Charts, tables, forms and anything read for
numbers get nothing.

### The stack

A surface paints its own background, so a mark with a negative z-index disappears
behind the background it is meant to bleed into. The component is three layers and
the host has to keep them apart:

- the host takes `class` - border, background, radius, and `overflow: hidden`;
- the stroke's canvas sits in an `inset-0` layer above that background;
- the content takes `contentClass` and sits above the canvas.

### How the stroke is found

`fitStroke` (`src/api/drop-stroke.ts`) works from a **clearance field**: for every
grid point on the surface and a bleed margin past its edges, the distance to the
nearest piece of content. Text and icons are obstacles; the paper past the edge is
open, so a stroke may run off the surface.

1. **Corridor.** Straight chords are swept across the field at eight angles, cut
   into runs of open samples, and scored by the visible brush width they could
   carry. A brush that crosses a surface edge scores higher than one that floats:
   marks flush to an edge have never failed a review, free discs did. The best run
   per side of the surface is kept, and near-ties (within 12 %) are interchangeable,
   so the seed decides *where* a stroke goes but never *whether* one is drawn - a run
   of identical cards either all draw or none do.
2. **Gesture.** The stroke takes 55-80 % of its corridor, bows by 8-18 % of its
   length toward the roomier side, and tapers from a fat end to a thin one at
   22-40 % of its width. The fat end goes where there is more room.
3. **Size.** The brush is bounded by the surface's short edge (`MAX_THICKNESS`, 42 %)
   **and** by an absolute width (`MAX_RADIUS`, 24 px): a brush is a physical thing,
   and a 330 px square given 42 % of its edge got a wave, not a stroke. The ink
   footprint is held under 20 % of the surface, shortened before thinned, and never
   below three widths long. A stroke that would be mostly off the surface is not
   drawn at all.
4. **Spatter.** Where there is room, a handful of small droplets around the fat end,
   smaller with distance, each on clear paper.

**Drops** (`fitDrops`) are the other gesture: two or three round dabs, largest first,
each taking the roomiest point left in the field, valued the same way as a corridor
sample so they sit against an edge or a corner before they float. The sizes step
down and the drops keep two and a half radii apart, so they read as one splash
rather than a row of coins. A drop is capped at `MAX_DROP_RADIUS` (20 px) and keeps
60 % of itself on the surface. Fewer than two fitting hands over to a stroke.

**Splotch** (`fitSplotch`) is one big circle filling the clear band beside the copy.
Its radius is `SPLOTCH_RADIUS` (0.9) of the surface height, so it leaves the paper
above and below and usually past the side too; what stays in view is the curve
toward the copy, a bracket of paint holding the text. It takes whichever side of
the copy is clearer, needs a band at least 24 px wide, gives up when nothing is in
the way (it would flood the surface), and is laid at 70 % concentration. Its
stamp's soft edge is held at the largest stroke brush's width rather than a share
of its radius: at a stroke's softness a 300 px circle faded over 200 px and dried
to a mist with no edge.

**Border** (`borderMark`) is a thin stroke round the perimeter, drawn like a frame:
it starts somewhere along the top, runs clockwise with a hand's wobble round
softened corners, thins as it goes and stops at 94 % of the way, so the gap says
drawn rather than printed. Its centreline runs just outside the edge, so the brush
overlaps the card and bleeds off it while the dried edge shows on the inside. It
fits any surface, so it is always available.

**Wash** (`washStroke`) is one brush wider than the surface is tall, run off both
ends, so the dried edge falls outside. The copy is **reserved**:
its measured boxes are merged into blocks (`mergeReserves`: boxes closer than
`RESERVE_MERGE_GAP`, 16 px, join, chains included, and a block that comes that
close to the surface's edge runs out past it), and two ticks after the wash lands
each block is lifted back out as a stack of capsules. A lifted cell dries, and the
flow does not cross into a dry cell, so the paint pools against the reserve's edge
and never sits under a word. It is laid at 55 % of the concentration.

**Glaze** (`glazeStroke`) is the same brush with nothing reserved, for a control
that is all label: a button has no open paper for a wash to keep to, so the paint
fills it whole and the label reads through. It is laid at 45 % of the
concentration, and it is only ever asked for (`kind="glaze"`), never cycled.

`fitMark` chooses between them. With `kind="auto"` a run **cycles** stroke, drops,
splotch and border by the member's turn, and the turn also rotates through the tied
corridors, so consecutive cards differ in gesture and in edge by rule rather than by
chance. A gesture that does not fit hands over to a stroke, then to drops, and only
when nothing fits is nothing drawn.

The catalogue marks this replaced were sized from the surface's short edge, so a
squarish card got a disc wider than itself - the three surfaces on which that
blobbed (245x205, 330x330, 403x142) were fixtures on the former showcase.

### How the stroke is painted

The stroke is a **scene** (`dropScene`, `src/api/drop-scene.ts`), authored in
TypeScript and handed to the engine as a raw document. It borrows the paper and
palette of a catalogue artwork (`avatar-wash`) and replaces only the timeline, so a
drop matches every other mark in the palette without a second source of pigment
data. The palette is trimmed to the pigments the drop actually lays down - one for
a stamp, two for a wet deposit - since every simulation cell carries state per
pigment. The document is authored inside the live lease through the player's
`{ scene: (module) => string }` source, because the palette comes from the wasm
module.

A **stroke** and a **border** are drawn: the pen travels the path, laying it in
spans of about 40 px (at most 12), one a tick, each span keeping the whole stroke's
radius profile so the dried mark is the one laid whole. Laid whole at the first
tick, a row-wide stroke read as a stamp dropped on the row. The pen moves at about
3 px/ms, and the host gives that time to the reveal's brushwork (`brushworkMs`),
at least the default 20 % and at most 50 % of the clock, so the ink still has time
to settle. Drops, a splotch, a wash and a glaze are laid down whole. Drops land one
after another, largest first, three ticks apart (about 45 ms at the default
reveal): drops that land on the same tick read as one stamp. Spatter is a single
flick and lands with the stroke.

| `deposit` | What it does |
|---|---|
| `wet` (default) | Charges the paper with water along the path first, drops the pigment into it, and adds a darker drop of the shadow pigment at the head. Blooms with a soft edge and granulates. |
| `stamp` | The pigment stroke alone. Flatter; kept for comparison. |

Droplets are flicked, not washed: little water and higher concentration, so they
dry with an edge.

### Live only

A generated stroke has no baked asset, so there is no strip and no still. The
player is asked for `live` outright, and where it cannot have it - no WebGPU, the
page already at its cap of `DEFAULT_MAX_LIVE_INSTANCES` (4), or the `still`
presentation, which never boots the engine for a mark - the surface shows
its ordinary hover state and **no mark**. That is the intended behaviour, not an
error; the old catalogue fallback was judged not worth keeping alongside. One
surface is one instance, whatever its size, and hover rarely holds more than one
open. A host that wants the marks calls `getEngineHost().warmWhenIdle()` (or
`warm()` from its own idle hook); without it the first pointer pays the engine
boot inside its own transition. A browser without `navigator.gpu` fetches and
compiles no wasm at all; one that has it fetches the module while the adapter
is asked for (see "Booting early").

The canvas is only as large as the mark needs (`strokeFrame`): the paint plus room
for the bloom, clipped to the bleed the surface allows, and never more elongated
than 3:1, because the square simulation grid is stretched to the canvas and a long
frame has cells several times wider than they are tall, which shows as blocks along
a thin edge.

The grid itself is sized for a drop, not a hero (`dropSimResolution`):
one cell per device pixel of the canvas's long edge, capped at 512 rather than the
256 a hero tier uses. A drop's edge is the brush stamp itself, rasterised on
the grid, and at 256 over a card-wide canvas a hairline border was two cells thick
and pixelated.

### Measuring the content

| Prop | What it does |
|---|---|
| `fonts?: DropFonts` | A `DropFont` (`font`, `lineHeight`, `align?`) per `data-drop-text` value. Text is then laid out **off the DOM** by Pretext, which returns real line boxes with no layout read. |
| `data-drop-text="<key>"` | On a text element, names the font it is set in. |
| `data-drop-obstacle` | On anything that is not text - an icon, an avatar, an image - measured as one box. |

A `DropFont`'s `font` string has to match the host's CSS **exactly**, and its `align`
has to match the text's alignment: Pretext measures off that description, so
centred copy declared without `align: 'center'` returns line boxes on the left and
the stroke is fitted to space that is not empty. Text with no declared font falls
back to `Range.getClientRects`, which is correct and costs a layout read per text
node.

### Runs

Wrap a grid or a list in `DropGroup`. Each `DropSurface` claims its index at init,
and the group's seed (from its `name`) is folded into every member's. The member's
**turn** (its index plus a small offset from the group seed) decides its gesture and
which tied corridor it takes; the seed decides bow, taper, length and spatter. Two
runs on one page start at different turns, so they do not mirror each other. There
is no bookkeeping of what a neighbour drew.

### How a stroke arrives and leaves

The engine runs the reveal. The canvas is held **invisible** until the player has
reported `live`, then fades to `peak` over 160 ms; a machine that cannot go live
never shows it. Leaving fades from where the paint dried over `exitMs` (180 ms), with
the canvas kept mounted through the fade. Under reduced motion an explicit live
request stays live and the player shows the settled frame at once.

`revealMs` (420 ms by default) is the hover clock, with the settle running 1.45x
that; the engine's 3 s default reads as a hang on a card. `progress` pins the stroke
at a point of its settle with the player paused, which is how the two deposits are
compared at the same instant.

### Colour

A live stroke takes `palette` directly (default `water`), which is exact. On a dark
surface the scene switches to luminous compositing, whose alpha saturates a dense
deposit: the stroke that is a translucent wash on white would dry to an opaque pale
bar on black. A dark stroke is therefore laid at under half the concentration, so
its alpha sits in the curve's ramp and carries the paper's texture, and the canvas
runs at 45 % of its opacity (`DARK_PEAK`). Both were judged by eye against the same
stroke on both grounds.

`tintSurface` warms the host toward the paint that landed on it, from
`PALETTE_PIGMENTS` - the `r_white` reflectances of the engine's own pigments, so
nothing reads a pixel back.

### Props

| Prop | Default | What it does |
|---|---|---|
| `as` | `div` | The tag the surface renders as. A surface has to BE the link or button it decorates. |
| `name` | `''` | Seeds the stroke, so one surface paints the same way across renders. |
| `trigger` | `hover` | `hover`, `select` (with `selected`), `focus` or `always`. |
| `shown` | | Overrides the trigger outright. |
| `fonts` | | Off-DOM measurement, above. |
| `palette` | `water` | The pigment palette. |
| `deposit` | `wet` | How the stroke is laid down, above. |
| `kind` | `auto` | `stroke`, `drops`, `splotch`, `border`, `wash`, `glaze`, or `auto` to cycle the first four along a run. `glaze` is for a control that is all label. |
| `spatter` | `true` | Droplets around the fat end where there is room. |
| `intensity` | `0.7` | Scales pigment concentration. |
| `peak` | `1` | Scales the canvas opacity. |
| `tintSurface` | `false` | Warms the host toward the paint. |
| `progress` | | Pins the stroke at a point of its settle. |
| `revealMs`, `exitMs` | `420`, `180` | The hover clock and the exit fade. |
| `generation` | `0` | Bumped to repaint with a fresh seed. |
| `onresolved` | | Reports the backend the player settled on, for a debug panel. |

### Example

```svelte
<DropGroup name="feature cards">
  {#each features as feature (feature.title)}
    <DropSurface
      name={feature.title}
      fonts={{ title: { font: '600 14px "Cabin", sans-serif', lineHeight: 20 },
               copy: { font: '400 14px "Cabin", sans-serif', lineHeight: 20 } }}
      class="rounded-xl border bg-card"
      contentClass="flex items-start gap-3 p-4"
    >
      <div data-drop-obstacle class="size-10"><Icon /></div>
      <div>
        <h3 data-drop-text="title" class="text-sm font-semibold">{feature.title}</h3>
        <p data-drop-text="copy" class="text-sm text-muted-foreground">{feature.copy}</p>
      </div>
    </DropSurface>
  {/each}
</DropGroup>
```

### Touch

A tap fires `pointerenter`, `pointerdown`, `pointerup` and **`pointerleave`**
inside the one gesture, so a hover trigger lit and went dark before anything could
be seen. A surface opened by a pointer that cannot hover keeps its stroke up, and
the next pointer that lands outside it takes it down. A mouse is unchanged.

### Off screen

A surface watches its own visibility. Until it comes within 250 px of the viewport
it fits no stroke and mounts no canvas; when it leaves again it gives both back. A
fit is **memoised** on what it was made from - the box, the props, the theme and
the fonts (compared by identity, so pass a constant) - and a resize settles for
120 ms before the stroke is fitted again.

### What it costs

The fit runs per surface on mount and again on resize. Measured in Node on the
current fitter, per call:

| Surface | Per fit |
|---|---|
| list row 420x62 | 0.49 ms |
| feature card 364x101 | 0.38 ms |
| wide card 900x180 | 0.43 ms |
| dense card 600x400, 12 lines | 0.57 ms |
| square card 330x330 | 0.20 ms |

Two things keep that number down: the field's step scales with the surface
(`strokeStep`), and the corridor sweep runs at 1.5 times that step and eight
angles, because it only has to find the corridor while the radius is fitted
against the finer field afterwards.

The live instance costs what any live artwork costs: a device, 50-90 ms to create,
and a simulation grid sized from the canvas's backing long edge (capped at 512 for a
drop, about four times the tick cost of 256, affordable because a drop holds one
checkpoint and two pigments). One surface is one instance, and it runs for well
under a second. A drop is never seeked unless a scrubber pins it with
`progress`, so it takes `checkpointBudgetBytes: 1` and holds no checkpoint.

Production keeps a live cap of four drop surfaces.
