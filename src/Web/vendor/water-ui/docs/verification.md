# Verification

What is tested where, what was verified in a browser, and the measured
performance numbers. The raw figures come from the infra README and the
package README; see those for the surrounding detail.

## Unit and integration tests

### `water-ui-core` (std only; no GPU needed)

| Area | What is asserted |
|---|---|
| Validation | `Scene::validate()` returns all errors, typed; per-palette/per-artwork validation |
| Seeding | `Seed`/`SubSeed` purposes, splitmix64 stream, lattice hash |
| Paper | four octaves + pooling + fibre, normalised coordinates, aspect-aware generation |
| Palettes | role indexing, `for_dark_surface()`, `MAX_PIGMENTS` |
| Stamps | paper-driven edge break-up, seeded radius jitter, mask rasterisation |
| Kubelka-Munk | zero thickness is clear, unit thickness recovers `Rw`, alpha conversion exact over white and bounded over black, two glazes darker than one |
| Easing | `ease(p) = 1 - (1-p)^2` mapping |
| Boundary | `tests/boundary.rs`: `domain` never reaches `application`; no `wgpu|serde|web_sys|js_sys` in `src/`; `[dependencies]` empty |
| Determinism | `tests/simulation.rs`: same seed is bit-identical, different seed differs |
| Stability sweep | 500 ticks at parameter extremes stay finite and bounded |
| Edge darkening | wet-on-dry disc rims heavier than centre (asserted `> 1.15x`) |
| Wash centre | a staining pigment's dried disc keeps at least 60 % of its rim density at the centre, clearly more than a sedimentary pigment of the same density; a full-load disc dries without losing pigment to the deposit clamp |
| Wet-on-wet spread | pre-wetted area spreads 90 % pigment radius `> 1.3x` further |
| Playback | `tests/playback.rs`: seek-vs-replay bit-equality, finish-immediately dryness, front-loaded elapsed-time advance, checkpoint bound |
| Mask raster | `tests/mask_raster.rs`: FNV-1a snapshot of `rasterize_mask_aspect` over 64 synthetic masks, captured from the original code and green on the accelerated one; degenerate polygons (fewer than three points) do not panic |

### `water-ui-infra` (GPU tests print and return early without a hardware device)

The default run checks `reveal_preserves_the_artwork` on one artwork at `Medium`
detail and finishes in seconds, debug or release. Its catalogue-wide sweeps at
`Large` are `#[ignore]`d; they take about an hour and need `--release`, where
they once aborted with a native exit code in debug on the reference machine:

```bash
cargo test -p water-ui-infra --release --test reveal_preserves_the_artwork -- --ignored
```

| Area | What is asserted |
|---|---|
| Document round trip | every catalogue scene round-trips through `scene_to_json`/`parse_scene_json`; newer/missing versions rejected before the body is parsed; `background` defaults to `"transparent"` when absent |
| GPU lockstep | `tests/gpu.rs`: CPU<->GPU mean absolute difference below **0.01** on both the finished image and the deposited-pigment field (128^2 sim); seeded replay bit-identical on the same device; 128 vs 1024 renders from one state agree in mean alpha; checkpoint seek equals straight replay (bit-identical readback); the checkpoint bound |
| Catalogue | `tests/catalogue.rs`: every id x palette x level x intensity validates; Small is simpler than Large; determinism; a CPU smoke render per id |
| Export | `PngExporter` unpremultiply, sRGB round-trip, valid PNG header |
| Scene tools (wasm crate) | every id builds on both surfaces with the same palette; unknown artwork/palette are typed; palette JSON documents accepted; surface/detail parsing; intensity monotone and in-bounds; strip stitching caps; manifest shape |
| Mask hashes | `tests/mask_hashes.rs`: every catalogue `SetMask` at every detail and both grounds, rasterised at the scene's own resolution and aspect, folded into one FNV-1a hash per detail against literals from the original code |
| Lucide icons | `tests/lucide.rs`: every test-set icon builds a valid scene for every detail and both grounds with the shipped hints; Small is simpler than Large; same inputs build identical scenes; every subpath is one line (a body stroke plus tapered pools, no pools at Small) set and dried before the underwash at every detail, with only the wash (and an enclosed detail's tint) stencilled; `fill` tints exactly the named subpaths; the mirrored hints equal the shipped table; the ink-first default keeps the sheet wet past 0.70 of its ticks (0.98 measured, against 0.61-0.63 wash-first). Unit tests in `authoring/svg.rs` cover the wash keeping to a concave icon's silhouette, pools at landings, turns and reloads, and arc flags packed without separators |

### Web (`water-ui`)

| Area | What is asserted |
|---|---|
| Scheduler | `scheduler.test.ts`: one rAF loop, visibility handling, frame clamping |
| Mode resolution | `mode.test.ts`: `resolveMode` matrix (auto/reduced/live/baked/static) and `fallbackOrder` |
| Baked manifest | `baked.test.ts`: `parseBakedManifest` caps (16 frames, 256 px), `stripFramePosition` mapping, load helpers |
| Assets | `assets.test.ts`: `defaultPaletteFor` stays in sync with `scripts/bake-manifest.json`; bundled lookup and fallback |
| Scene documents | `scenes.test.ts`: version-first rejection, `paletteKey`, icon sources through `iconScene` (element list serialisation, built-in hints merged under caller hints, empty-hints default, the plain-SVG fallback), the vanilla `lucide` `IconNode` assignability |
| Player static rung | `playback.test.ts`: `iconStaticBackend` routes a baked icon to its final and an unbaked one to the SVG backend |
| Components | `components.test.ts`: `detailForEdge` thresholds, `seedFromName` determinism/FNV-1a, `artworkOptionsFrom` defaults, `hostSurface` |

## What was verified in a browser

- **Stage 2 (wasm adapter + TS API) was verified live in Chrome 153**: WebGPU
  worked end to end, wasm module 778 KB / 277 KB gzip, warm GPU init 59-90 ms,
  steady frame ~0.2 ms.
- The progress log records the engineered visual outcomes (wash over light
  reads as watercolour after the refinement pass; Luminous accepted for dark
  hosts; aspect-aware accents re-checked). All visual review was done by the
  orchestrator, not by the worker agents.

## The reveal instruments

`water-ui-wasm/examples/bloom_frames.rs` exports the `avatar-wash`
donor used by `bloomScene` and renders authored scene JSON at selected ticks:

```bash
cargo run -p water-ui-wasm --example bloom_frames --release -- donor donor.json 320
cargo run -p water-ui-wasm --example bloom_frames --release -- render bloom.json bloom-frames 400 150 2,8,16,26,38,52,70,90,115,150,220
```

Build `bloom.json` by passing the donor through `bloomScene` with the tile's
size, reading seed, slope and token colour. The render command validates the
document through the Rust parser before painting.

`bloom_cadence` replays 60 Hz refreshes through that scene's paint phase, with
the tile's 5200 ms duration and 0.5 tail, and reports how many distinct frames
it presented, the refreshes after the first 200 ms that repeated the previous
frame, and CPU and frame timings:

```bash
cargo run -p water-ui-wasm --example bloom_cadence --release -- bloom.json
cargo run -p water-ui-wasm --example bloom_cadence --release -- bloom.json --discrete
```

With tick blending (`blendTicks`) no refresh after landing should repeat;
`--discrete` presents whole ticks for comparison.

Two `water-ui-infra` examples exist to check the reveal rather
than squint at it. Both are CPU-reference by default and take catalogue ids
and palettes:

```bash
cargo run -p water-ui-infra --example settle_probe --release -- crescent-moon 20
cargo run -p water-ui-infra --example reveal_timing --release -- <out_dir> crescent-moon moonlight 16
```

**`settle_probe`** (`[id] [every] [gpu]`) prints one row per sampled tick:
tick, total water, wet-cell count, suspended pigment, deposited pigment. Read
it against the tail: the water and wet-cell columns should fall to zero as the
sheet dries, and the suspended-to-deposited handover is where the visible
settling happens. A tail that "looks dead" is either out of water (nothing to
act on), pigment already deposited (nothing left in suspension), or flow that
stopped; the columns say which. A third argument of `gpu` runs the wgpu engine
and reads the grid back each sample, so the two ports can be compared across
the whole run rather than only at the finished frame.

**`reveal_timing`** (`<out_dir> [id] [palette] [frames]`) renders `frames`
evenly spaced in wall-clock progress: it seeks by progress, so it follows the
playback's `Reveal` curve and lands in the viewer's time (the paint phase in
the first ~600 ms, the tail over the rest) instead of the simulation's. It
writes `frame-00.png`..`frame-NN.png`, a `strip.png` contact sheet over a
light ground and `strip-dark.png` over a dark one (4-column grid, 256 px per
cell), and prints per frame the wall-clock millisecond, simulation tick, mean
absolute difference from the previous frame, covered area and alpha-weighted
centroid. The verdict block prints the covered area at 25/50/100 % of the
paint window (the pen should have most of the artwork down by the time the
paint phase ends), whether the tail stays alive (its minimum frame-to-frame
MAE, and whether it decays monotonically - a stall that then jumps is as wrong
as a dead tail), and `--reference <dir>` diffs the final frame against an
earlier run. Choreography flags (`--tip-scale`, `--paint-spread`,
`--bloom-trail`, `--settle-fraction`, `--settle-budget`, `--wet-sheen`, ...)
sweep parameters without rebuilding.

The visual review of those captures (the luminous review's Folder B) found:

- **Stair-stepped edges are gone** on every piece: the cubic B-spline fix
  confirmed in the browser (`index-after-resolution-2.png` has a smooth
  contour). The edge fix is the one confirmed improvement.
- **Light surfaces integrate well.** Reports, onboarding, invites-accept,
  confirmations and history-empty are the strongest - artwork reads as painted
  watercolour, is well placed and clear of text.
- **Dark mode is the weak case.** The index wash band reads murky/grey on the
  dark surface - the same grey-dirt defect as the luminous tuning review - and
  is the only piece that looks like a blob rather than translucent watercolour.
- Several small accents (dashboard title band, settings swatches, integration
  bands) are so small they barely register; not wrong, just low-impact.

Perf: the existing single-instance numbers below stand; the multi-instance
measurement (several artworks sharing one engine host) is pending.

## Lucide visual review

The review below is of the first, stencil-and-mark mapping and its hint pass.
The ink-and-wash mapping that replaced it was reviewed by rendering all
eighteen icons with `render_lucide` at 48 px and 512 px on light and dark
grounds (`slate`, plus `ember` and `water` for eight of them): every icon
reads at both sizes without a hint. Known weaknesses: `fingerprint` is at the
limit of what 48 px holds, the lines are near-black and marker-like in `slate`
where `ember` and `water` read as paint, and on a dark ground the places the
loose wash misses show as dark slivers inside an outline.

The eighteen Lucide-derived icons were rendered at 48 px and large, on light
and dark ground, and reviewed in three batches by a vision model with the
orchestrator adjudicating (PNGs in `scratchpad/out/lucide/`); the nine that
failed or needed tuning were re-rendered with per-icon hints
(`scratchpad/out/lucide-hinted/`).

| Verdict | Icons |
|---|---|
| Pass as generated | `calendar`, `bell`, `phone`, `heart` (review A); `scale`, `megaphone`, `server`, `rocket` (review C) |
| Pass large; small-size legibility needs tuning | `book-open`, `database` (review B) |
| Fixed by the hint pass | `clock`, `database`, `flag`, `sprout` (hinted re-review) |
| Partly fixed; small-size mark congestion remains | `cpu`, `fingerprint`, `battery`, `syringe`, `key` (hinted re-review) |
| Cannot work from a line icon | none. `key` is the closest; the hand key (round head, visible hole, two teeth) stays the reference |

The hint pass resolved every cleanly-structural failure (leaf fill, cutout
closure, pole attachment, ellipse weight, hand contrast) and left the remaining
problems as small-size mark congestion, which is tunable rather than structural.
Nothing regressed between the plain and hinted renders.

## Measured performance

### Native GPU (NVIDIA GeForce RTX 5060 Laptop GPU, wgpu 30.0.1 via Vulkan, Windows 11, release)

From `examples/render_native.rs`, seed 42, 256^2 sim, 4 pigments:

| Measurement | wash (320 ticks) | crescent_moon (360 ticks) | glaze_pair (400 ticks) |
|---|---|---|---|
| Device + pipeline init | 2.2-6.5 s (first run of the process; shader compilation) | - | - |
| GPU straight run, per tick (incl. stroke uploads and checkpoints) | 0.58 ms | 0.76 ms | 0.49-0.53 ms |
| GPU render 512^2 incl. readback | 68-91 ms | 80-84 ms | 78-83 ms |
| GPU 8 reveal frames 256^2 (seek + replay + render) | 163 ms | 244 ms | 243 ms |
| CPU reference, per tick | 28.6 ms | 21.5 ms | 20.4 ms |
| CPU render 512^2 | 166 ms | 94 ms | 120 ms |
| **CPU<->GPU finished frame, mean abs diff** (linear premultiplied RGBA, Subtractive) | 0.0010 (max 0.137) | 0.0003-0.0005 (max 0.067-0.093) | 0.0-0.00005 (max 0.005-0.103) |

Whole-catalogue render (every id, the three detail levels that existed when it was
measured, both grounds) took 8.7 s.
Small catalogue renders cost 20-50 ms on the GPU, Large 60-200 ms.

### Mask rasteriser

`rasterize_mask_aspect` went from `O(cells x points)` to `O(band area + cells)`
with two bit-identical culling passes: each segment is walked only over its
bounding box expanded by `feather + radius`, and the even-odd inside test is
pre-bucketed per row. Median of 5 runs, `--release`, on the RTX 5060 Laptop
(Vulkan):

| Case | Before | After | Speed-up |
|---|---:|---:|---:|
| `Path` mask, 16 points, 384 grid | 5.95 ms | 0.23 ms | 25.6x |
| `Path` mask, 96 points, 384 grid | 22.05 ms | 0.55 ms | 40.0x |
| `Path` mask, 400 points, 384 grid | 116.2 ms | 1.69 ms | 68.7x |
| `Polygon` mask, 96 points, 384 grid | 36.77 ms | 11.94 ms | 3.1x |
| Whole catalogue, every `SetMask`, `Large` | 378.2 ms | 166.7 ms | 2.3x |
| Whole catalogue, every `SetMask`, `ExtraLarge` | 792.2 ms | 382.0 ms | 2.1x |

The `Path` variant (the one the flattened-SVG feature feeds) is 20-110x
faster; `Polygon` 1.3-3.5x, bounded by the inside test. The final-gates run
re-measured the whole catalogue at 165.4 ms (`Large`) and 391.3 ms
(`ExtraLarge`), inside the mask worker's ranges. Bit-identity to the original
output is asserted by the FNV-1a snapshot tests named above, which go red under
a deliberately wrong band.

### Browser (Chrome 153, Windows 11, RTX 5060 Laptop GPU; 512^2 canvas, 256^2 sim grid, the former showcase's defaults)

| Measurement | Value |
|---|---|
| wasm module | 652,953 B, 274,570 B gzip with `wasm-opt -Os` (binaryen 132); 966,642 B / 339,648 B gzip when the build machine lacks `wasm-opt` and the build script skips the pass. The `iconScene` surface added +163 KB raw / +56 KB gzip before optimisation. |
| GPU init (adapter + device + pipeline compile, once per page) | 59-90 ms warm; ~2.1 s cold (`engine.stats().initMs`) |
| First painted frame after a cold `createArtworkPlayer` | 1.1-1.6 s warm (from `performance.mark` around module load, engine init, first presented frame; the former showcase exposed `watercolour:first-paint`) |
| Steady-state scheduler cost | ~0.2 ms per frame (CPU step + render submission; `getScheduler().stats()` histogram) |
| Checkpoints | ~44 MB per live instance in the browser (10 checkpoints at 256^2 x 4 pigments) |
| Baked assets | 5.4 MB on disk as WebP, from 20.3 MB as PNG (400 files: 100 sets x 4 files, of which the twelve `lucide-<name>` sets are 96) |

Methodology: `performance.mark`/`performance.now` around module load,
`WatercolourEngine.create`, first paint and each scheduler tick; single-run
spot checks on the machine above. The repeatable harness is below.

### Benchmark harness

`packages/water-ui/bench/` builds plain scenario pages (`avatars`, `tabs`,
`empty`, `hero`, `drops`, `wash`, `edge`, `mixed`; `?s=<name>&n=<count>`) from
the package's public components, and `run.mjs` drives them in real Chrome
through Playwright against a production `vite build` served by `vite preview`.
It depends on nothing but the package's own source, so it runs against any
revision of the engine.

```bash
pnpm --filter water-ui build:wasm     # needs wasm-opt on PATH (npm i -g binaryen)
pnpm --filter water-ui bench                                   # all scenarios x all profiles x 3
pnpm --filter water-ui bench -- --scenarios "avatars&n=80,tabs" --profiles desktop,phone-low --repeats 2
pnpm --filter water-ui bench -- --no-webgpu --headed --out /tmp/wc
pnpm --filter water-ui bench -- --url https://localhost:5173/ --ignore-https-errors --wait 10
```

Profiles are `desktop` (no throttle), `laptop` (CPU 2x), `phone-high` (CPU 4x,
390x844 at DPR 3) and `phone-low` (CPU 6x, 360x740 at DPR 2). CPU throttling
does not slow the GPU, so phone rows are a lower bound. Scenarios run in a 6000 px tall viewport at the profile width (`--viewport-height`), because the scheduler pauses artwork outside the viewport and a component below the fold would never finish. Each run is a fresh
Chrome (cold caches) with `--enable-unsafe-webgpu
--enable-dawn-features=allow_unsafe_apis --enable-precise-memory-info`. It writes
one JSON per run plus `summary.md` and `summary.json` (median of repeats) to
`bench/results/<timestamp>/` (gitignored).

Per run: time to ready and first artwork (from mount), long tasks, long
animation frames and total blocking time, interaction latency (input to the
second following frame) and Event Timing for the tab, edge and drop clicks and
hovers, rAF callbacks per second over an idle window after settle (target 0),
WebGPU call counts (encoders, passes, copies, submits, `writeBuffer` bytes,
buffer and texture bytes allocated, live and peak estimates, pipelines) in total
and per rAF frame, live WebGPU canvases, JS heap after GC, and wasm, glue, JS and
image transfer bytes. "Submit drain" is `onSubmittedWorkDone` after a sampled
submit: an approximation of GPU time, not a timestamp query. Compare runs by
diffing two `summary.json` files.

To attribute main-thread time inside the engine, build the wasm with
`WATERCOLOUR_WASM_PROFILE=1 pnpm --filter water-ui build:wasm`,
which keeps the name section, and record a CPU profile of the scenario (DevTools,
or CDP `Profiler` from Playwright). Wasm-opt inlines single-caller functions, so
a function's self time can include a callee that no longer appears by name.

`bench/boot.mjs` times the engine boot on a scenario page, each repeat in a
fresh Chrome: `node bench/boot.mjs --scenario wash --repeats 6 --headed`
(`--dist <dir>` builds into and serves another directory, so two engine builds
can be probed in turn). It reports `initMs`, the adapter and device requests,
the first tier's asynchronous compile, the engine's own creates, the time from
engine-ready to the first presented frame, when the deferred tier finished, long
tasks, and the longest `requestAnimationFrame` gap inside each stage, which is
how a presentation stall with an idle main thread shows up.

### Engine boot (Chrome 158, Windows 11, RTX 4070 SUPER, D3D12; `wash`, headed, fresh profile per run)

Median of 12 runs each, the two builds interleaved; ms.

| Stage | Before | After |
|---|---|---|
| `requestAdapter` (the page's capability probe) | 93 | 99 |
| `requestDevice` | 31, or 260-330 inside the browser's first ~0.7 s | same |
| First-tier asynchronous compile, wall | 224 (25 pipelines) | 216 (22 pipelines) |
| The engine's own creates, wall | 94 (one clamped `setTimeout` each) | 5 |
| `initMs` less `requestDevice` | 324 | 225 |
| Engine ready to first presented frame | 60 | 60 |
| Deferred tier compiled, after engine ready | - | 105 |
| Longest frame gap during compile / creates | 22 / 18 | 19 / 18 |
| Long tasks during init | 0 | 0 |

Compiled one at a time the 25 pipelines take 1.1 s (`render` 112 ms,
`fs_render` 121 ms, the simulation passes 23-89 ms each); in parallel on Dawn's
workers they take about 0.2 s, bounded by `fs_render`, and the longest frame
gap in that window was 52 ms across the runs before and 24 ms after. The one stall measured is `requestDevice` when it lands in the first
~0.7 s of a freshly launched browser (260-330 ms, presentation frozen for its
length); issued later it takes 31 ms and holds no frame. A fresh Chrome per run
puts every benchmark boot in that window about half the time. The 60 ms from
engine ready to the first frame is the scene, not the boot: about 16 ms creating
the instance (8 ms of it the simulation-resolution paper noise), 15 ms in the
first step's stamps, and the wait for the next frame.

`--sequence` runs one profile directory through a first load just after
launch (`cold`), two more navigations in the same browser (`warm-nav`), a
relaunch on the same profile (`warm-launch`) and one more navigation
(`warm-launch-nav`), with times from navigation start. `--page early.html` and
`--page preload.html` are the bench page with what an SSR host adds to its head
(the inline adapter/device script; that and the preload hints), and
`--query "prewarm=1&hydrate=400"` starts the boot at module evaluation and holds
the mount back 400 ms.

### Engine boot from navigation start (same machine; `--sequence --headed --repeats 5`)

Median ms from navigation start, the navigation after a relaunch on a used
profile (`warm-launch-nav`, the quietest of the warm phases; n = 5 each).
"Before" is the engine with none of the boot work, "at mount" the boot as it
now runs when nothing starts it early.

| | Before | At mount | `prewarmEngine()` | + early script and preload |
|---|---|---|---|---|
| Boot starts (adapter asked for) | 115 | 125 | 51 | 25 |
| Adapter | 187 | 178 | 137 | 105 |
| Module loaded | 260 | 296 | 138 | 125 |
| Device | 298 | 266 | 190 | 137 |
| Pipelines compiled | 307 | 308 | 202 | 165 |
| Engine ready | 402 | 315 | 208 | 171 |
| First presented frame | 465 | 380 | 268 | 232 |
| Mount to first presented frame | 385 | 235 | 192 | 176 |

The same on a fresh profile just after launch (`cold`): first presented frame
at 943, 813, 912 and 955 ms, with ranges of several hundred ms that overlap:
the page itself mounts anywhere from 70 to 840 ms after navigation in a browser
that is still starting, and the device request stalls there (below). The cold
pipeline compile is 227 ms before and 165-180 ms now. With the mount held back
400 ms the engine is ready before it, and the first frame follows the mount by
68-70 ms warm (213 ms cold), which is the scene's own work: creating the
instance, its first step, and two frame boundaries.

What sets the warm floor, about 200 ms from the first script: the adapter
request (80-90 ms; 40 ms at best), the device request (31 ms), creating 22
pipelines from Dawn's cache (6 ms of compile, about 30 ms in all with the
engine's own creates and their validation), and the 60-70 ms from engine ready
to the first frame. The first three are round trips to the GPU process and run
strictly in that order.

- **Dawn's shader cache persists.** The first-tier compile is 165-230 ms on a
  fresh profile and 5-8 ms on every later load, including after the browser
  is restarted.
- **The slow `requestDevice` is a browser-launch effect.** In 90 navigations
  of an already running browser it took 29-54 ms in 87 and 111-129 ms in three (all
  the second navigation after a relaunch); in the first navigation after a
  launch it took 28-277 ms, and 250-264 ms in all five runs where the early
  script issued it 200 ms after a first launch.
- **What bounds the cold compile.** Alone in a fresh browser, `fs_render`
  compiles in 129 ms, `render` in 107 ms, the simulation passes in 38-86 ms
  each, `generate_paper` in 66 ms and a trivial fragment shader in 25 ms (DXC;
  with `use_dxc` off the first tier takes 430 ms instead of 205 ms). Parsing
  the modules is 10 ms. In parallel the 22 took 205 ms because the display
  pipeline was asked for last and waited for a worker; asked for first, 154 ms
  in isolation and 165-180 ms in the engine. Removing parts of `shade` one at a
  time (the luminous branch, the presence taps, the state taps, the
  Kubelka-Munk layers) saved 8-25 ms each and 59 ms together, so no one part
  of it is the cost. The main worktree's fused passes and paper tooth measured
  the same in total (215 ms in parallel, `fs_render` 133 ms alone,
  `velocity_solve` 109 ms).
- **The wasm** is 833 KB, 354 KB gzip, 287 KB brotli, loaded with
  `instantiateStreaming`. It links no shader compiler (wgpu's WebGPU backend
  only); the largest items are the catalogue authoring (85 KB in one function)
  and read-only data (about 170 KB: shaders and artwork).

Native (`render_native --bench`, "device init", 8 interleaved runs): 1173 ms
median (888-3519) before, 456 ms (362-1047) after. Before, the time was
instance creation and adapter enumeration across Vulkan, D3D12 and OpenGL
(1.1-5.2 s); the modules took 8 ms and all 22 pipelines 20-100 ms.

## Limitations

- **Single alpha per pixel** (`ALPHA_SOFTNESS = 0.6`): a chromatic glaze loses a
  little saturation over white and glows brighter than physical over dark; a
  dense body pigment still reads as an opaque slab over dark (that is what the
  `for_dark_surface()` palettes are for).
- **CPU/GPU not bit-exact**: a few boundary cells dry one tick apart under
  fused-multiply-add rounding. Mean difference stays three orders of magnitude
  inside the 0.01 tolerance; see the measured table.
- **Luminous pale greens and yellows read slightly grey on dark**: bodies are
  translucent glazes whose alpha grows with presence, and a pale colour at
  partial alpha over near-black greys. The pale lift and chroma gain limit
  it; a thin moss wash still reads a little olive. Preview hook exists
  (`luminous_variants` in `render_native`), not shipped.
- **A luminous outline wobbles at the cell scale**: the paint mask rounds a
  binary deposit's staircase but cannot recover a sub-cell edge, and a
  one-cell mark keeps its full weight rather than being rounded. The grid is
  fixed per detail tier rather than raised, because the simulation is not
  scale invariant; see "Resolution" in `pigment-and-compositing.md`.
- **The 600 ms brushwork runs close to the frame budget on the largest
  artworks.** The paint phase of a default 3 s reveal affords 216 ticks (36
  frames at 60 fps, `DEFAULT_TICK_BUDGET` = 6 a frame). Every unstaged artwork
  now asks for less at every tier: at most 211 (`footprints` at `extraLarge`,
  5.9 ticks/frame), the four wide scenes 200-206 at `large` and `extraLarge`
  (they were 255-318 and 317-397, so they slipped and drew at about half
  speed), and the median artwork 160 at `large` and 185 at `extraLarge`. The
  tail then runs 0.67 ticks/frame (at most 96 ticks over 144 frames). At a 512
  grid a tick costs ~0.8-1.4 ms on the GPU (an earlier measurement; per-tick
  numbers in the resolution report), so the busiest paint frames carry ~5-8 ms
  of simulation there; only an explicit `simResolution` takes a reveal to 512,
  the largest tier's own grid is 384. Two things still exceed the budget and
  slip rather than stutter: a reveal shorter than 3 s affords proportionally
  fewer paint ticks (a 1200 ms accent 86, which `selection-edge` at 88 and
  `tab-underline` at 85 sit on at `extraLarge`), and the staged
  `hub-dawn-ridges` runs 140-350 ticks a stage, paced by the host's seek
  rather than by the reveal curve.
- **Baked assets stay at their baked detail**; the resolution override applies
  to live mode only.
- **Worker agents could not view images**, so visual verdicts came from the
  coordinator and the vision review, not from the build agents.
- **Checkpoint buffers live on the GPU only**; no host-side spill.
- **`GpuEngine::apply` submits one command buffer per operation and `render`
  blocks on readback** - fine for authoring and export; an interactive host
  would want to batch.
- **Device init is not instant** (about 0.4-1 s native, 0.25-0.3 s cold in the
  browser plus the device request; see "Engine boot"). Natively it is the
  Vulkan instance and device; in the browser, the present shader's compile.
  A native `wgpu::PipelineCache` is not wired up: on the desktop driver
  measured the pipelines cost 20-100 ms and the driver caches them itself. It
  was not measured on Android.
- **Baked strip cross-fade is not a true linear blend**; at 10-12 frames the
  difference is not visible.
- **`quality` is accepted but inert**; `offscreenCanvas` is probed but not used.
- **No texture-based rendering path**; output is buffer-based (no 256-byte row
  alignment concerns), which is fine for these sizes.
- **Performance numbers are single-run spot checks**, not a harness.
