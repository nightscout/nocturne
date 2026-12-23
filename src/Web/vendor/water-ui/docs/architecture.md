# Architecture

The engine follows Clean Architecture. The dependency direction is strictly
inward: domain and application live in `water-ui-core` with **zero
dependencies**, infrastructure (wgpu/WGSL, serde documents, export, catalogue)
depends on core, and the wasm adapter depends on infra. On the web side the
wasm crate is the adapter and the TypeScript API plus Svelte components plus
are the presentation layer.

```
domain (pure data + functions)
   ^
application (ports, CpuEngine, Playback, use cases)   <- water-ui-core (std only)
   ^
infrastructure (GpuEngine/WGSL, scene documents, export, catalogue)   <- water-ui-infra
   ^
web adapter (wasm-bindgen)                            <- water-ui-wasm
   ^
presentation (TS API, Svelte components)    <- water-ui
```

## Layers

| Layer | Location | Contents |
|---|---|---|
| Domain | `core/src/domain/` | Pigments, palettes, paper, operations, timeline, scene validation, the simulation grid, the reference simulation step, stamp rasterisation, Kubelka-Munk optics, the `Image` type. Pure data and pure functions; no I/O, no GPU, no serialisation, no wall clock. |
| Application | `core/src/application/` | The ports a backend implements, the reference `CpuEngine` (ports implemented with domain code), the `Playback` controller, command-style use cases, the `Reveal` timeline builder, and the `choreography` timeline transform. Callers supply elapsed time; nothing here schedules. |
| Infrastructure | `infra/src/` | `gpu` (wgpu/WGSL `Simulator` + `Renderer`), `document` (serde `SceneDocumentV1`), `export` (PNG, frame sequences), `authoring` (artwork catalogue, Lucide icon authoring in `svg.rs`). Everything platform-specific lives here so core stays `std`-only. |
| Web adapter | `wasm/src/` | `web.rs`: the wasm-bindgen surface (one shared `WatercolourEngine`, per-scene `SceneInstance`); `scene_tools.rs`: platform-neutral scene construction, intensity, strip stitching, the baked manifest. |
| Presentation | `packages/water-ui/` | `src/api/*.ts` (player, capabilities, engine host, scheduler, mode resolution, baked/static assets, scene documents), `src/components/*.svelte`, baked assets in `assets/`, wasm output in `src/wasm/`. |

## Ports and use cases

The three ports (`core/src/application/ports.rs`) are what every backend
implements:

| Port | Responsibility | Reference impl | GPU impl |
|---|---|---|---|
| `Simulator` | `load` a scene, `apply` operations, `step`/`tick` the grid, `snapshot`/`restore`/`release` checkpoints | `CpuEngine` (`application/cpu.rs`) | `GpuEngine` (`infra/src/gpu/engine.rs`) |
| `Renderer` | resample the sim grid to an output size and run the optics rules | `CpuEngine` via `domain::optics::render` | `GpuEngine` compute pass (`render.wgsl`) |
| `Exporter` | encode an `Image` to bytes | `PngExporter` (`infra/src/export.rs`) | - |

Use cases (`core/src/application/use_cases.rs`) are command-style wrappers over
the ports: `CreateScene`, `UpdateScene`, `ApplyOperation`, `Advance`,
`AdvanceByElapsed`, `ExportFinished`. `Playback<S: Simulator>` (`playback.rs`)
drives a scene through its timeline with play/pause/reset/seek/finish and an
artistic duration mapping, and `Reveal` (`reveal.rs`) builds a standard
mask/wash/drop-in/glaze timeline. Hosts supply elapsed time by calling
`advance_by_elapsed` from their frame clock; the engine never schedules.

## The choreography pass

`application::choreography` (`choreography.rs`) is a timeline-to-timeline
transform that makes a reveal read as drawn. Applied at one choke point,
`authoring::choreograph_scene` (called from `ArtworkCatalogue::by_id_for_with_resolution`
and the legacy `wash`/`crescent_moon`/`glaze_pair` constructors), so the bake,
the native examples and the live path all get the same reveal. Each authored
stroke becomes a narrow, wet tip track walking its path, with a `Water` halo
at the authored radius trailing a few ticks behind for pigment to bloom into.
Invariants: the footprint is unchanged (the halo is the authored stamp),
pigment and water totals are preserved (tip concentration and water scale by
`1/tip_scale`, the authored water is split between tip and halo), and nothing
crosses a `Dry`/`DryAll`/`SetMask`/`ClearMask` boundary. Strokes are sequenced
across a budget of `paint_spread * paint_end`, paced by path length, so the
pen draws one mark after another. `choreograph_scene_with` plus
`by_id_for_unchoreographed` are the seam for tuning.

The same choke point bounds what a reveal costs, in two places.

- **The brushwork** has to be simulated in the frames its wall clock gives it.
  A default 3 s reveal paints in its first fifth, 36 frames at 60 Hz, and
  `Playback` runs at most `DEFAULT_TICK_BUDGET` (6) ticks a frame, so the paint
  phase affords 216 ticks; one that asks for more slips and draws slow on every
  machine. Choreography leaves the last stroke about half-way through the
  authored ticks (0.52 at most), so `Style::ticks` holds every artwork to
  `MAX_AUTHORED_TICKS` (410) whatever its detail level's tick scale. The wide
  scenes are authored at that length; `ExtraLarge` (tick scale 1.25) would take
  most artworks past it and is held there instead.
- **The tail** (every tick after the last stroke) is cut to `MAX_TAIL_TICKS`
  (96) by `reveal::trim_tail`, and the settle is then sized for what is left
  (`settle_after_last_stroke`: 2.5 e-foldings of the film over the tail,
  whatever its length), so the sheet still takes the whole of the tail's wall
  clock to dry. The tail used to be 55 % of every timeline and grew with the
  detail level; past a hundred or so ticks the extra ones barely move the
  picture, and the wide scenes spent a third of theirs on a sheet that was
  already dry. Events after the cut land on the new last tick in their order,
  so the closing `DryAll` still ends the timeline.

A staged artwork (`choreograph_stages`) keeps its stage windows: a host seeks
between them linearly, so they are equal by construction and not trimmed. A
caller that passes a settle fraction to `choreograph_scene_with` gets the
authored length with a fixed-fraction tail, for tuning.

## Progress curves

`Playback` maps wall-clock progress `p in 0..1` to simulation ticks through
one of three `ProgressCurve`s (`application/playback.rs`):

| Curve | Mapping | Used when |
|---|---|---|
| `FrontLoaded` | `ease(p) = 1 - (1 - p)^2` | the original default: the wash lands fast, then settles |
| `Linear` | `tick = round(p * total_ticks)`, one-for-one | a caller drives `advance_to_progress` with its own easing |
| `Reveal { wall_split, tick_split }` | piecewise linear: `tick_split` of the ticks run inside `wall_split` of the wall clock, the rest over the rest | the default curve for every `Playback` |

`Reveal` separates wall-clock from simulation ticks because the paint phase
needs many ticks inside its ~600 ms while drying needs few over the ~2.4 s
tail; running the whole tail at paint tick rate would blow the frame budget.
For the catalogue at the default 3 s that is up to 5.9 ticks a frame while
painting (at most 211 ticks in 36 frames, `footprints` at `ExtraLarge`) and
0.67 a frame over the tail (at most 96 ticks in 144 frames), so one tail frame
in three has no tick to run; a host that wants the frames between ticks
interpolated turns on tick blending (`Playback::tick_blend`).
`wall_split` defaults to `DEFAULT_PAINT_WALL_FRACTION` (0.2); `tick_split` is
read off the scene by `ProgressCurve::reveal_for` as the tick of the scene's
**last stroke event** — the moment the pen leaves the paper — so the wall-clock
paint phase covers exactly the brushwork and the tail covers the spread, bloom,
settling and drying that follow it. A timeline with no strokes falls back to its
last `Dry`, then to `0.3`, and both splits are clamped to `0.05..0.95` so
neither phase can degenerate to zero length.
On the wasm surface, `setProgressCurve("reveal")` rebuilds the curve for the
loaded scene at the default paint fraction, and `createInstance(..., settleFraction,
paintWallFraction)` overrides the split per instance; the TypeScript `tail`
option is the complement (`1 - tail`) of `paintWallFraction`.

## How the boundary is enforced

- `tests/boundary.rs` in `water-ui-core` fails the build if a
  `use wgpu|serde|web_sys|js_sys` appears anywhere in `src/`, if `domain/`
  reaches into `application/`, or if `[dependencies]` in the core manifest is
  non-empty.
- The crate graph is enforced by the dependency declarations themselves:
  infra depends only on core, wasm depends only on core and infra, and the
  TS package depends only on Svelte/Tailwind as peers (no runtime npm deps).

## Explicit mappings

**Domain to scene document.** The domain types are serde-free. `SceneDocumentV1`
(`infra/src/document.rs`) mirrors them field-for-field in plain serde structs
and the `to_document` / `from_document` mappers are explicit, so a schema
change is a deliberate new version rather than a silent field addition.
Operations and masks are externally tagged (`{"brush": {...}}`) because
`serde_json`'s `arbitrary_precision` feature (enabled elsewhere in the
workspace) breaks internally tagged enums on floats. `parse_scene_json` reads
`version` first and rejects anything but `1` with a typed
`UnsupportedVersion` error before the body is parsed. See
[scene-format.md](scene-format.md).

**Scene to GPU state.** Every per-cell field is packed into one `array<f32>`
**state** buffer and one **scratch** buffer (`StateLayout` / `common.wgsl`),
which keeps the port inside WebGPU's default eight storage buffers per stage
and makes a checkpoint a single `copy_buffer_to_buffer`. A pass that reads a
field at its neighbours writes the result to the other buffer, so no pass
reads its own output; the next reader takes the field from there, and the
last writer of the tick puts it back in `state`, which holds every field
between ticks: the solve leaves the projected velocity in `scratch`, where
advection and `transfer` read it, and `transfer` writes it back with the
water and the suspended pigment; the saturation `transfer` leaves goes to
`scratch`, where `capillary` reads it at each neighbour before writing the
cell's own into `state`. A tick therefore needs no buffer copies, and a batch of ticks
is one compute pass (each dispatch is its own usage scope, so WebGPU orders
its storage writes before the next dispatch's reads).
The composite mode travels in the state header (`StateLayout::pack` writes
`grid.composite_mode.flag()` into the spare float after `dry_rate`;
`render.wgsl` reads it), so checkpoints and both backends read the mode from
the same state. The engine's `load` builds its grid with
`SimulationGrid::new(..).with_composite_mode(scene.composite_mode())`; until
it does, the GPU renders subtractively and the luminous lockstep test skips.

**Geometry.** The simulation grid is square and is stretched to the scene's
`size_hint`. Grain, pooling octaves, stamps and feathers are measured in an
isotropic metric (`scene::isotropic_scale`: shorter side `0..1`, longer
`0..max(aspect, 1/aspect)`) so they stay round after the stretch. `PaperField::
generate_with_aspect`, `paint::rasterize_path_aspect` / `rasterize_mask_aspect`
and `SimulationGrid::aspect` (packed in the state header) carry the aspect;
the fluid step itself is deliberately square-metric, except for the
standing-water swirl, whose noise is sampled in the isotropic metric so its
eddies stay round.

**Swirl determinism.** The swirl's stream function is value noise over an
integer hash, a pure function of (cell corner, tick, seed). The tick and the
swirl seed (`SimulationGrid::tick`, `swirl_seed`, derived from the scene seed)
sit in the state header, so a checkpoint restores the swirl's phase with the
rest of the state and a seek replays it exactly; the GPU advances its tick
in the step's last dispatch (`capillary`, cell 0). Both backends
stop counting at `grid::MAX_TICK` (`2^24`, the largest integer the `f32`
header slot holds exactly), where the swirl's phase freezes. Every division
the swirl needs is done once on the host (`swirl::Geometry`) and passed in the
uniform, so the shader's stream function uses only hashing, `floor`,
addition and multiplication.

**Tick plan.** With the shipped parameters a wet tick is seven dispatches in
one compute pass: `velocity_solve`, `solve_tail`, `swirl_distance_h`,
`swirl_stream`, `blur_advect`, `transfer`, `capillary`. The swirl is not a
transport pass of its own: its two dispatches only leave the tapered stream
function in scratch, and `blur_advect` adds the current to the velocity that
carries suspended pigment (the technique is sudoaquarelle's; see
[pigment-and-compositing.md](pigment-and-compositing.md)). The host skips
those two when `swirl_speed` is `0` or it knows the sheet is dry (after load
or `DryAll`), which leaves five; the gather reads the stream function only at
wet cells, so a stale one is never used.

**Lucide icons.** A Lucide icon is a 24-grid element list (`[tag, attrs]`
pairs: `path`, `circle`, `rect`, `line`, `ellipse`, `polyline`, `polygon`).
`authoring/svg.rs` flattens each element to subpaths tagged closed/open (the
path grammar `M L H V C S Q T A Z` absolute and relative, cubic/quadratic
subdivision, arcs sampled via the endpoint-to-centre parametrisation), maps
the 24 grid into `0.1..0.9` of the square frame, and paints it as ink and
wash. Lucide icons are stroke-only and carry no fill semantics, so nothing is
made solid by guessing from topology (the first mapping stencilled every
closed subpath as a body and laid open ones as fat marks, which left most
icons unrecognisable). Instead every subpath, closed or open alike, is a
`Shadow` brush line along its own path at about the Lucide stroke width,
longest first; a `DryAll`; then one loose, pale underwash in `BaseWash`
flooded over the set lines and left wet. A closed subpath is an outline. The
one solidity derived from geometry is a closed subpath wholly inside a larger
closed one and at most half its area (a chip's core): it takes a second tint
in `Accent` between lines and wash.

A line is a thin translucent body stroke (0.66 of the true half-width, a
glaze rather than near-black) with tapered pool strokes over it wherever a
brush dwells - the landing, the lift, both sides of a sharp turn, and a
reload part-way along a long run - each starting at nearly full width and
tapering to a point, so the line swells and darkens there and runs lighter
and thinner between. `RadiusProfile` is linear, so the pressure profile is
built from these overlapping strokes rather than one stroke's radius. A line
shorter than a pool is a single dab, and at `Small` each line is one denser
stroke with no pools (a 96-cell grid cannot hold them and the line must stay
legible at 48 px).

The wash is laid from the inside out (`Frame::wash`) within a soft stencil that follows the icon's silhouette
loosely: on a coarse grid, the cells near any stroke or inside any closed
subpath are dilated until neighbouring parts join, eroded back a little
further than they grew (so a lone line such as a flag's pole or a sprout's
stem keeps no wash), and the largest region's boundary is traced, smoothed,
shifted and wobbled by the seed so it misses the lines a little. The convex
hull it replaced put colour in the empty space of concave icons; the hull
blob remains only as the fallback for an icon whose silhouette region is too
small to hold a wash (a single line).

The `inkFirst` hint (default `true`) can be set `false` for the opposite
order: wash, `DryAll`, tint, lines. The wash must then be bone dry under the
lines - a line laid into a damp wash feathers and a 48 px icon is lost -
which leaves only the thin lines to settle, so a wash-first icon is dry at
about 0.6 of its ticks where an ink-first one, like a catalogue icon, is wet
until 0.98. The finished pictures are much the same. Per-icon
hints (`fill`, `markRadius`, `smallMarks`, `holes`, `bodyRole`, `markRole`,
`tintRole`, `wash`, `washScale`, `tint`, `inkFirst`) tune the mapping;
`IconHints::default()` is the untuned behaviour and the TypeScript
`ICON_HINTS` table ships the few built-in entries. Every line is drawn at
every detail level: at 48 px the output pixels, not the 96-cell grid, limit
legibility (a `Small` render at 160 or 256 cells is indistinguishable). The
JSON crosses the wasm boundary at `iconScene`: the TypeScript side serialises
the element list and the merged hints and passes them to the binding,
`parse_icon_elements` / `parse_icon_hints` parse them, `svg_icon_scene` authors
the scene (id `lucide-<name>-<palette>-<seed>`), and the finished scene JSON
returns for the engine to load.

## Which simulation rules run in shaders

| Shader | Entry points | Rule (CPU reference) | Deviation from CPU reference |
|---|---|---|---|
| `velocity.wgsl` | `velocity_solve` (or `velocity_divergence`) | Curtis UpdateVelocities (`sim::pass_velocity`), the divergence of `pass_divergence` and the first two `pass_jacobi` iterations, per 32x32 tile with a two-cell ring in workgroup memory; `velocity_divergence` (16x16 tile, no iterations) when the iteration count is under 2 or over 8 | none |
| `pressure.wgsl` | `solve_tail` (or `jacobi_pair_a`, `jacobi_pair_b`, `jacobi_a`, `jacobi_b`, `project`, `project_q2`) | Curtis RelaxDivergence: the remaining `pass_jacobi` iterations (6 of the shipped 8) and `pass_project` in one dispatch, per 32x32 tile with a halo of one cell per iteration in workgroup memory. Past that halo: two iterations per tiled dispatch, then the projection | none (`project_q2` reads the correction from `q2` when the dispatch count is odd) |
| `flow.wgsl` | `blur_advect` (or `blur_h`, `blur_v`, `advect` past `BLUR_MAX_RADIUS`), `swirl_distance_h`, `swirl_stream` | Curtis FlowOutward + MovePigment (`pass_blur_h/v`, `pass_pigment_share`, `pass_advect`, one tiled dispatch: the blurred mask and each cell's pigment share go through workgroup memory), the stream function of the standing-water swirl (`sim::swirl_stream_tick`: `pass_swirl_distance_h`, then `pass_swirl_distance_v` and `pass_swirl_stream` in one tiled dispatch), which the gather reads as `sim::swirl_faces`, and the tick counter `step` advances | none (`swirl::Geometry` reaches the shader through the uniform) |
| `transfer.wgsl` | `transfer` | Curtis TransferPigment + evaporation, capillary absorption, drying (`pass_transfer`) | none |
| `capillary.wgsl` | `capillary` | Curtis SimulateCapillaryFlow (`pass_capillary`), exchange and bloom in one dispatch | none |
| `apply.wgsl` | `apply_brush`, `apply_water`, `apply_lift`, `dry_all` | `paint::apply_*`, `sim::dry_all`; uploaded stroke stamps or analytic dab coverage | f32 coverage rounding for dabs |
| `render.wgsl` | `presence_taps`, `render`, `fs_render` | `optics::render`: cubic B-spline reconstruction (16 taps, ~4× the cell reads of bilinear; each tap position's presence and inside share computed once per frame by `presence_taps`), granulation, mixed KM layer, premultiplied conversion in the mode read from the state header | f32 transcendental precision only |

Brush, water and lift stamps and masks are rasterised on the CPU by the shared
`domain::paint` code. A mask goes over as a field; a stamp as
the rect holding its non-zero coverage, which the apply pass is dispatched over
(a zero-coverage cell is left as it was). Shared
constants in the shaders (`DRAIN_DEPTH`, `ALPHA_SOFTNESS`, `LUMINOUS_*`, ...)
mirror the `pub const`s in `domain::sim`, `domain::paint` and `domain::optics`;
tunable parameters travel in the `Params` uniform.

Dabs carry a point, uniform radius and paint charge. `DabStamp` resolves the
seeded radius and raster bounds on the CPU; the GPU samples coverage and its
neighbor gradients from the paper field. Consecutive dab events share a
compute pass with their simulation ticks when checkpoints are disabled.
Control operations split these batches, and seeds retain the timeline index.

A live instance with `blendTicks` set (the glucose bloom's) caches two rendered
tick images in premultiplied linear RGBA16 textures while playing. Between
adjacent ticks, presentation blends those images with half a tick of latency,
without advancing the simulation or repeating optics. A missed tick, a restore
or a reload discards the older image. Finished, paused and seeking scenes use
direct presentation, which releases the images; the blend pipeline is cached
per format and shared by forks.

### Stamps and masks

`rasterize_mask_aspect` was `O(cells x points)` - distance to every outline
segment for every cell, plus an even-odd cast over every edge. Two culling
passes make it `O(band area + cells)`, both bit-identical: each segment is
walked only over its bounding box expanded by `feather + radius` (a cell
farther than that is `0` for that segment), and the even-odd inside test is
pre-bucketed per row so a cell casts only against the edges its row's y-range
spans; cells outside the polygon's vertex bounding box skip the cast entirely.
The `Path` variant (the one the flattened-SVG feature feeds) runs 20-110x
faster, `Polygon` 1.3-3.5x. Bit-identity is proven by FNV-1a snapshot tests
over 64 synthetic masks (`core/tests/mask_raster.rs`) and over every catalogue
`SetMask` at every detail and both grounds (`infra/tests/mask_hashes.rs`),
captured from the original code and shown to go red under a deliberately wrong
band; degenerate polygons (fewer than three points) fall back to an empty
per-row edge table rather than panicking.

### Known CPU/GPU deviations

- The CPU and GPU are no longer **bit-exact** after the visual-refinement pass:
  the faster, less damped flow makes drying decisions sensitive to
  fused-multiply-add rounding, so a few boundary cells dry one tick apart on
  the two backends. The finished-frame mean absolute difference stays at or
  below 1e-3 (a factor of ten inside the 0.01 tolerance); isolated cells reach
  max differences of 0.07-0.14.
- `render.wgsl` differs from `optics::render` only in f32 transcendental
  precision.

## Checkpoint policy and memory bounds

Checkpoints are taken at tick 0, at every event tick and every `every_ticks`
(32). When the backend's capacity is full the oldest periodic non-event
checkpoint is released, and if none remain no more are taken. Capacity is
`min(budget / checkpoint_bytes, 64)` on the GPU (`clamp(.., 1, 64)` on the CPU
reference, which always keeps tick 0's):

- Native budget 256 MB (`water-ui-core`): a checkpoint is
  `(10 + 2*pigments) * cells * 4` bytes - 25 MB at 512^2 with 8 pigments
  (10 checkpoints), 4.7 MB at 256^2 with 4 pigments (54).
- Browser budget 48 MB (`water-ui-wasm`, a fraction of the native
  budget because several instances share one device and browsers cap GPU
  memory per tab): 10 checkpoints at the catalogue's 256^2 x 4 pigments, about
  44 MB per live instance.

The budget is per instance: `createInstance` takes it as a fifth argument, and
paint drops (`DropSurface`) pass 1 byte unless a scrubber is driving
them, so an unscrubbed drop holds no checkpoint; nor does a
`releaseAfterFinish` player, which nothing can seek once it has let go.

`Playback` falls back to reload-and-replay from tick 0 when no checkpoint
precedes the seek target. Seeking restores the nearest checkpoint at or before
the target and replays; `seek(t)` + `step` is bit-identical to a straight run
(tested on the CPU engine).

## GPU work bounds

Every buffer, command buffer and dispatch the engine issues is bounded ahead
of the driver (`infra/src/gpu/engine.rs`), so no scene, canvas or replay can
grow one past what the device can carry or run one past the two-second
watchdog Windows resets the display driver at:

- **Allocations are checked against the device limits** before creation
  (`max_buffer_size`, and `max_storage_buffer_binding_size` for storage
  buffers) and refused with an `EngineError`. wgpu reports an oversized buffer
  as an uncaptured error after the fact, which would fault the device for
  every instance sharing it.
- **Ticks are encoded sixteen per command buffer** (`TICKS_PER_SUBMIT`), a few
  tens of milliseconds at the 512^2 maximum on an integrated GPU. `Playback`
  steps from one event or periodic-checkpoint tick to the next in one call, and
  the engine keeps what it encodes (ticks, applies, checkpoint copies) in one
  open batch, submitted when it holds sixteen ticks, ahead of an upload into
  the state (`Dry`, `Settle`, a mask), or with the first band of the next
  present. Each apply in a batch has its own stroke uniform (a dynamic offset)
  and its own region of the stamp arena, since every upload lands before the
  batch runs.
- **The optics pass is dispatched in row bands** of at most 2^20 output pixels
  (`RENDER_PIXELS_PER_DISPATCH`), each its own submission, so a large canvas or
  export raises the number of dispatches rather than the length of one. A
  presented frame is drawn in the same bands, scissored.
- **Render paper is generated on the GPU and cached.** The render-resolution
  paper is written by `paper.wgsl` straight into its buffer, bit-identical to
  `PaperField::generate_with_pixel_scale` (integer splitmix64, products fenced
  against fused multiply-add, an integer round-to-nearest division), in bands
  of at most 2^20 pixels, each its own submission, sent at once because the
  buffer is shared. It is kept in a cache the template engine shares with every
  fork, keyed by paper, size, aspect and pixel scale and bounded at 8 MB
  (`PAPER_CACHE_BYTES`), so a remount at the same size skips generating it.
  The simulation-resolution paper stays on the CPU: stamp rasterisation reads
  its height per cell on every stroke, and the state upload carries it.
- **Buffers are pooled.** A scene's state, scratch, stamp, uniforms,
  checkpoints and render buffers go, when it is replaced or its engine is
  dropped, to a pool the template engine shares with every fork, and the next
  scene of the same shape takes them (a reused state is cleared where its upload
  skips zeros, a reused scratch cleared whole, both inside the batch). The pool
  holds at most 16 MB (`BUFFER_POOL_BYTES`); past that the oldest are
  destroyed, since a dropped buffer's memory otherwise waits for the browser's
  garbage collector. A released checkpoint the open batch may still copy into
  joins the pool only once the batch is submitted or dropped.
- **GPU timestamps** (`GpuEngine::gpu_timings`, `stats().gpuTickMs` /
  `gpuRenderMs`) are taken when the adapter offers `TIMESTAMP_QUERY`; a sample
  starts only when the last one has been read back, so nothing waits on it.
- **At most 32 submissions are in flight natively** (`MAX_IN_FLIGHT_SUBMISSIONS`):
  the 33rd blocks on the oldest, so an unattended replay (bake, tests) cannot
  pin unbounded driver memory. The browser paces its own queue.
- **Blocking waits time out** after 30 s (`GPU_WAIT_TIMEOUT`) and return an
  error instead of stalling the process on a wedged driver.
- **Device errors are recorded, not panicked.** The context installs an
  uncaptured-error handler; the first validation/out-of-memory/internal error
  is kept and every later submission returns it (`GpuContext::check`). Natively
  wgpu's default handler would abort the process; in wasm it would leave the
  module unusable. The f32 readback frame and its staging buffer are created
  on first readback, so a presenting instance never holds either: `present`
  shades each pixel straight into the swapchain texture (`fs_render`).
- **Pipelines are built in two tiers** (`infra/src/gpu/pipelines.rs`). The
  engine is created with what a first frame runs: the simulation passes,
  `presence_taps`, `generate_paper` and, in the browser, the present pipeline
  in the canvas format. `DEFERRED_ENTRY_POINTS` (the `render` compute pass of
  the readback and export path) are held as `LazyCompute`s, and the present
  pipeline per format and the tick blend sit in caches; all of them compile on
  first use and are shared by the template engine's forks. A frame that needs
  one before it exists creates it synchronously, so it waits on the compile
  rather than drawing without it, and a failed create is an uncaptured error
  that `GpuContext::check` reports.
- **The browser compiles off the presenting thread** (`infra/src/gpu/warm.rs`).
  wgpu 30 has no asynchronous pipeline creation and cannot adopt a
  `GPUComputePipeline` made outside it, so each tier is first requested from
  the raw `GPUDevice` with `create*PipelineAsync`, and wgpu's synchronous
  creates then hit Dawn's cache, each in a task of its own (a
  `MessageChannel` message; `setTimeout` is clamped to 4 ms once nested). The
  deferred tier is requested in the background once the engine is up. The
  requests go out display pipeline first and the compute passes in reverse plan
  order: Dawn's workers take them in order, there are fewer workers than
  pipelines, and the slowest compile asked for last finished last.
- **The browser boot's stages overlap** (`packages/water-ui/src/api/engine-host.ts`).
  The module is fetched as soon as `navigator.gpu` is seen, while the adapter
  is asked for; the device is asked for by the host as soon as the adapter is in
  hand, and both are handed to the engine, which asks WebGPU for each and is
  answered with the one already requested. A host can start all of it before
  hydration (`water-ui/prewarm`; see "Booting early" in `public-api.md`).
- **A native context opens the platform's first-choice backend alone**
  (`GpuContext::try_new`: Vulkan, or Metal), and every backend only when that
  offers no discrete or integrated GPU or `WGPU_BACKEND` is set. Enumerating
  D3D12 and OpenGL as well was most of a native cold start.

## Future native integration points

`water-ui-core` (domain + application) and `-infra` (wgpu + WGSL)
are portable as-is; the wasm crate is ~400 lines of glue. No Kotlin/UniFFI
work exists or is planned in this deliverable - a native host would supply a
backend of the same shape:

- `Simulator`: `load` (allocate state for the sim resolution and palette),
  `apply` (rasterise with `domain::paint`, upload, add), `tick`/`step`,
  `snapshot`/`restore`/`release` with a stated capacity;
- `Renderer`: resample the sim grid to any output size and run the `optics`
  rules (the WGSL in `-infra` is a direct port to copy from, or drive
  `GpuEngine::present` to a `wgpu::SurfaceTarget` via
  `GpuContext::create_window_surface`);
- `Exporter` if the host needs encoded bytes; otherwise consume `Image`
  directly;
- a clock: call `Playback::advance_by_elapsed` from the host's frame callback;
- asset loading and scheduling for the baked/static fallback paths.

The reference list in the infra README gives the same contract from the wgpu
side: allocate the packed state/scratch buffers from `StateLayout`, port the
eight `.wgsl` files (plain WGSL, no extensions), upload stamps from
`domain::paint`, and drive `Playback` from the frame clock.
