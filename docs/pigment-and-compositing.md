# Pigment and compositing

The optics live in `crates/water-ui-core/src/domain/optics.rs`
(reference) and `crates/water-ui-infra/src/gpu/shaders/render.wgsl`
(GPU, a direct port with only f32 transcendental precision as a deviation).
This page documents the model as implemented, the two output modes and their
limits, the paper model, and the numerical limits of the simulation.

## The Kubelka-Munk model as used

Every pigment carries per-RGB-channel Kubelka-Munk absorption `K` and
scattering `S`, plus three Curtis behaviour coefficients:

| Parameter | Role |
|---|---|
| `k` (`K` per RGB channel) | Absorption coefficient |
| `s` (`S` per RGB channel) | Scattering coefficient |
| `density` (`rho`) | Settling: how strongly the pigment deposits, including out of standing water, and how far moving water can keep it suspended |
| `staining_power` (`omega`) | Resistance to lifting, and how hard the pigment bites into the fibres while the film is still wet |
| `granulation` (`gamma`) | How strongly paper height modulates deposition |

`Pigment::from_reflectance(Rw, Rb)` derives `K`/`S` from a designed reflectance
over white `Rw` and over black `Rb` with Curtis's formulas:

```
a = 1/2 * (Rw + (Rb - Rw + 1) / Rb)
b = sqrt(a^2 - 1)
S = arccoth((b^2 - (a - Rw)(a - 1)) / (b(1 - Rw))) / b
K = S(a - 1)
```

Inputs are clamped to `0.002 <= Rb <= Rw - 0.002` and `Rw <= 0.98` to avoid
the singularities at `Rb = 0`, `Rw = 1` and `Rb >= Rw`. A layer of thickness 1
over white reproduces `Rw` (tested). Twelve built-in pigments ship.

Every pixel is rendered as **one mixed layer**:

```
Kx = sum(t_k * K_k),  Sx = sum(t_k * S_k)
```

where `t_k` is the pigment's *optical* thickness (below), modulated at output
resolution by paper height for granulating pigments. With
`beta = sqrt(Kx^2 + 2 Kx Sx)`:

```
R = Sx * sinh(beta)/beta / (a/b * sinh beta + cosh beta)
T = 1 / (a/b * sinh beta + cosh beta)
```

The formulation stays finite as `Sx -> 0` (the `sinh(beta)/beta` and `a/b`
special cases) and `beta` is capped at 40. Layers stack with Curtis's
two-layer formula (`composite`). Output is linear RGB; sRGB encoding is the
exporter's job.

### Optical thickness

The simulation's pigment amount is not a KM thickness. A cell's amount is
deposited plus a fixed share (`wet_pigment_visibility`) of its suspended
pigment, whatever the film's depth, so paint is visible at nearly full
strength the moment it lands instead of darkening in as it settles. The
pixel's *total* amount `A` (summed over pigments) maps to optical thickness
through a saturating curve, and each pigment takes its share of the result:

```
g   = A^optical_gamma
t   = optical_max * g / (g + optical_mid)
t_k = amount_k * t / A
```

The exponent above 1 keeps faint halos faint. The ceiling means a wash only
approaches masstone, never black. With the defaults (`optical_gamma = 1.25`,
`optical_max = 4.0`, `optical_mid = 1.8`) a typical dried wash body (amount
about 0.4) lands at thickness about 0.6, under the swatch at 1, a full
deposit (amount 1) reads past it at about 1.4, and a drying rim or pool
(amount 2 to 4) at 2.3 to 3.0. The knee is deliberately soft, the shape of
sudoaquarelle's dilution curve (`2.2 g / (g + 3)`, where the half point is
well above a wash body's load): a rim has to read several times as dense as
the body it borders to be seen as a dried edge, here about five times, and a
harder knee (`2.5`, `0.7` gave under three) flattens both toward one tone.
Saturating the total rather than each pigment is what keeps an
overlap from stacking masstones: two glazes still read darker than one, but
three approach the mixture's masstone instead of brown-black. Presence (the
luminous alpha field) goes through the same curve; the luminous outline mask
reads the raw amount.

### Surface correction

A gum-arabic film reflects part of the light at its surface and reflects
light trying to leave it back inside, which deepens heavy paint. The
reflectance of the layer over its ground is corrected with Saunderson's form
as Sudo Aquarelle uses it, `R' = (1 - k1)(1 - k2) R / (1 - k2 R)`, blended in
by `clamp(t * surface_coverage_gain, 0, 1)` so bare paper and faint halos are
untouched. For the transparent export the correction is applied as a
per-channel factor `q = R' / R` to *both* the on-white colour and the light
the coverage layer returns, so alpha rises by the light the film withholds,
the pixel still composites to the corrected colour over white, and
`rgb <= alpha` holds. In Luminous mode it scales the on-white colour.

### The wet look

While a film is present (`wet_look = clamp(depth / sheen_depth, 0, 1)`) the
colour mix reads richer, as water index-matches the particles: its
scattering falls by `wet_scatter_loss` and its absorption rises by
`wet_absorb_gain`. The ground under it darkens by `wet_darken` and a faint
sheen is added. None of this touches the coverage mix, so alpha and the
artwork's edge do not move as it dries, and a dry frame is bit-identical to
one rendered with the wet look off. The paper's capillary saturation is not
used for a lingering damp look because it does not fall as the sheet dries.

## The subtractive to-RGBA approximation

Standard "over" compositing wants one alpha, but a glaze's colour lives in
per-channel transmittance. The exported pixel is `CompositeMode::Subtractive`
(the default, `Background::Transparent`):

```
return_c = T_c^2 / (1 - R_c)       light that goes down, reflects off white, returns
alpha    = 1 - lerp(min_c(return_c), mean_c(return_c), ALPHA_SOFTNESS)
rgb_c    = max(0, (R_c + return_c) - (1 - alpha))    premultiplied
```

With `ALPHA_SOFTNESS = 0` this is exact over white for every channel. The
shipped `ALPHA_SOFTNESS = 0.6` pulls alpha toward the mean transmittance so a
medium wash stays translucent over a dark ground instead of saturating as soon
as one channel is absorbed; the cost, bounded per channel by
`ALPHA_SOFTNESS * (mean - min)` and asserted in the tests, is a slight loss of
saturation in strongly chromatic glazes over white.

**Stated limits.** Over black the transmitting channels glow brighter than the
physical `R_c` (worst channel error at thickness 0.15 asserted `< 0.3`); over
mid tones the interreflection term `1/(1 - R*B)` is not background-aware. A
dense body pigment (e.g. cerulean in the normal palette) still reads as a
fairly opaque slab over a dark ground. This is an approximation chosen so the
output reads as watercolour on light grounds and as translucent glow on dark
ones in any compositor, not a claim of physical accuracy.

## The Luminous display mode

A pale glaze over a dark ground cannot glow under Subtractive compositing (a
thin yellow returns almost no light of its own), so dark hosts use an explicit
second mode, `CompositeMode::Luminous`, selected by
`Background::TransparentOnDark`. Over a dark ground the paint is shown as
coloured light: a glaze whose opacity grows with how much paint is there,
coloured by the mix's on-white colour `W_c = R_c + return_c` pushed toward
its hue.

```
body  = LUMINOUS_ALPHA_MAX * (1 - 2^(-presence / LUMINOUS_ALPHA_HALF))
tooth = 1 + (textured / plain - 1) * LUMINOUS_ALPHA_GRAIN
alpha = clamp(body * tooth, 0, 1) * smoothstep(0, LUMINOUS_ALPHA_TOE, presence)
      * smoothstep(LUMINOUS_EDGE_LO, LUMINOUS_EDGE_HI, mask)
G_c   = mean(W) + (W_c - mean(W)) * LUMINOUS_CHROMA_GAIN
alpha = 1 - (1 - alpha)^(1 + LUMINOUS_PALE_LIFT * Y(G_dry))
rgb_c = G_c * alpha
```

`presence` is the pixel's soft-dilated optical thickness. Alpha is the
density carrier: a light wash lets the night through, a pool or rim glows
nearly solid, and `LUMINOUS_ALPHA_MAX` keeps even a heavy body a glaze rather
than a slab. The on-white colour darkens as paint thickens, so an alpha flat
across the body would show every pool as a dark cloud; with alpha rising, a
pool reads deeper and more opaque instead. The chroma gain
exists because an on-white colour is paper plus pigment, a pale opaque tint
over a dark ground; pushed toward its hue it reads as light. A pale colour
at partial alpha over near-black reads as grey or olive, so the pale lift
raises alpha with the colour's luminance `Y`, read from the dry colour so
the film never moves alpha.

Five display decisions are folded in:

- **Outline from where the paint is, not how thick it is.** A dried deposit is
  bare or at full thickness cell by cell (a body reads `0.00 | 1.00 1.00 ...`
  across its edge), so its outline is a staircase of cells. The coverage term
  alone put the edge at the far tail of the reconstructed ramp, where a dense
  body saturates within a quarter of a cell: a one-pixel edge tracing every
  step, which over black read as blocks. The outline now comes from a separate
  `mask`. Each tap counts as inside the paint when its cell holds more than
  `LUMINOUS_MASK_THICKNESS = 0.02`, or when at least `MASK_MAJORITY = 5` of its
  8 neighbours do (that closes pinholes and fills a staircase's inner corners
  without growing a straight edge). The flags are blended with the same cubic
  weights, and the largest over pigments is `mask`. Its 0.5 contour is the
  smoothest outline the cells allow, and its ramp is set by the cubic, not by
  the thickness. Measured on a binary slanted band at eight output pixels to
  the cell, the edge climbs from a tenth to nine tenths of its alpha in about
  half a cell at any thickness; the coverage term alone did it in 2 pixels on
  a dense body. The thickness term still fades thin glazes and halos. Internal
  rims and overlaps do not touch the mask, so they never open onto the ground.

- **Tooth in alpha, damped.** The paper's tooth reaches alpha through the
  granulation ratio (`textured / plain`), damped by `LUMINOUS_ALPHA_GRAIN`,
  so a translucent wash shows the paper's grain as glaze density. The
  presence itself is the plain, dilated mix, so a thin spot never opens a
  pit onto the ground.
- **Presence dilation.** A wash's deposit has genuine pinholes where paper
  tooth left cells almost bare; a per-pixel alpha would open each onto the
  ground as a dark pit. The coverage term uses the deposit's presence
  (deposited + visible suspended thickness) **soft-dilated** around each of
  the 16 cubic reconstruction taps and blended with the same weights. The
  dilation is the larger of the tap cell's own value and a fourth-power mean
  of its 3x3 neighbourhood, weighted by a Gaussian on cell distance
  (`2^(-d^2)`, normalised to sum to 1, so the weights are exact in `f32` and
  the shader needs no `exp`):

  ```
  presence(tap) = max(tap, (sum_ij w_ij x_ij^4)^(1/4))
  ```

  A bare cell ringed by `t` comes back at `0.93 t`, so pits still close; a
  uniform field comes back unchanged, so a wash's body is untouched; a mark
  thinner than a cell keeps its own value instead of being averaged away;
  and a cell beside a boundary grades with its neighbours' values instead of
  copying the largest of them, so the alpha edge follows the deposit's
  sub-cell position rather than the lattice.
- **Damped grain in colour.** Colour comes from the granulated mix damped
  toward the plain one by `LUMINOUS_GRAIN_STRENGTH`
  (`plain + (textured - plain) * strength`), so granulation reads as
  mottling inside a continuous glow rather than stone. The paper's low-frequency
  pooling octaves sit in the same height field the granulation term reads, so
  they are damped by the same factor; the pooling the simulation deposited
  (plain thickness) is untouched.
- **Colour floor and ceiling.** Colour is evaluated at no less than the
  larger of `LUMINOUS_COLOUR_FLOOR` and the pixel's presence, and at no more
  than `LUMINOUS_COLOUR_CEILING` optical thickness. A very thin glaze's
  on-white colour is nearly white, and white times a small alpha over black
  is grey; raising a boundary or pinhole to its presence gives it its
  neighbours' colour, as it already has their alpha, so the body does not
  wear a pale rim. Past the ceiling an overlap's on-white colour only
  darkens toward mud, which over a dark ground stops reading as light.
  Between the two the colour follows the deposited thickness.

`rgb <= alpha` always holds. Luminous is a display choice, not physics, and
over white it does not agree with the subtractive result.

**What keeps a translucent body from greying.** The constants are one value,
`LUMINOUS_TUNING`, so `render_with_luminous_tuning` can render alternatives.
A pale glaze at partial alpha over near-black is grey. Three terms keep a
translucent body coloured: the colour is evaluated at no less than the
presence and the colour floor, the chroma gain pushes it toward its hue,
and the pale lift lays pale colours more opaque. A saturated, flat alpha is
not the alternative: it leaves density to the colour alone, which darkens
with thickness, so wherever the deposit varies several-fold the pools read
as dark clouds.

**Resolution.** A finer grid is not the fix for a blocky outline. The fluid
moves in cells per tick, so a 512 grid paints a different picture from a 256
one (on a 5:1 strip of brush strokes they came out thinner and their dry ends finer).
Every reveal runs its detail tier's own grid whatever the canvas size, so a tier
is one painting at every size, and the outline is smoothed in the render by the
mask above. At 256 over a 900 px hero a cell is 3.5 px; the mask rounds its
staircase to a gentle wobble.

**Known limitation.** A thin pale-green or yellow wash (moss) still reads
somewhat grey-olive on dark at partial alpha, even with the pale lift. Lifted
areas inside a body (the shoreline foam) show the night ground, so they read
as dark smudges where on white they read as paper. A preview hook
(`luminous_variants` in `render_native`) exists but is not shipped.

### When each mode is chosen

| Page background | Mode | Palette to use |
|---|---|---|
| Light | Subtractive (`Background::Transparent`) | normal palettes (`moonlight`, `water`, ...) |
| Dark | Luminous (`Background::TransparentOnDark`) | **normal palettes** (Luminous already adds presence; `for_dark_surface()` palettes would only lower alpha and drain colour toward white) |

The `<palette>_dark` variants (`Palette::for_dark_surface`, `Pigment::luminous`)
are for **subtractive compositing on dark only**: they thin and pale pigments
(`Rb x 0.3`, `Rw` pushed away from its mean and lifted toward 1, `K`, `S x 0.5`)
so a glaze can glow through transmitted hue light. Neutrals (Payne's grey, lamp
black) glow little by construction.

## The paper model

`sample_height(u, v)` in `domain::paper` sums:

- four octaves of hash-based value noise (fine grain, from `grain_scale` cells
  across the sheet, x2.3 per octave);
- two low-frequency **pooling** octaves at `0.1x` and `0.05x` the grain
  frequency, weighted `POOL_WEIGHT = 0.6` against the grain;
- a **fibre** term stretched along `x`;

all scaled by `height_amplitude` around `0.5`. Capillary capacity follows the
same height. The pooling octaves are what give a wash its broad cloudy patches:
water flows downhill into them (`slope_gain`), the stroke lays more water in
them (`STROKE_WATER_PAPER_GAIN`), and pigment is carried with the water.
Granulating pigments additionally read the full field at output resolution
(fine grain + fibre streaks) through `granulation_gain`.

**Tooth and relief inside the paint.** The background is transparent, so the
sheet can only show through the paint itself. Two thickness terms do that for
every pigment, granulating or not, and both are added to the granulation
factor (`optics::render_with_luminous_tuning`, `render.wgsl` `shade`):

```
grain_k = 1 + (paper_tooth + granulation_k * granulation_gain) * (0.5 - h_out) * 2
            + relief
relief  = clamp(-slope * paper_relief * clamp(px_per_cell - 1, 0, 1),
                -RELIEF_LIMIT, RELIEF_LIMIT)
```

`paper_tooth` (default `0.3`) lays any wash a little heavier in the hollows of
the output-resolution paper height `h_out`. `paper_relief` (default `2.0`)
reads the slope of the *simulation* paper height toward the bottom right,
reconstructed with the derivative of the cubic B-spline weights over the same
16 taps as the pigment, so paint on a slope facing away from a top-left light
reads denser and paint facing it thinner, as if the sheet were lit across its
tooth. Reading the simulation's field (not the crop-sized output paper) keeps
the term identical through any crop. It fades out as the output falls from
two pixels per simulation cell to one, where the tooth is finer than a pixel
and would only speckle a small icon. Being thickness terms, both vanish where
there is no paint, leave `rgb <= alpha` intact, and reach the Luminous alpha
and colour through the same damping as granulation. Set either to `0` to turn
it off.

**Aspect awareness.** Distances are measured in the isotropic metric of
`scene::isotropic_scale` (shorter side `0..1`, longer `0..max(aspect, 1/aspect)`),
so grain, pooling octaves, stamps and feathers stay round on non-square scenes.
The fluid step itself is not aspect-aware (square grid by design): its per-cell
diffusion, advection and blur distances are still stretched with the grid. The
standing-water swirl is the exception: its eddies are sized in the isotropic
metric.

**Standing-water swirl.** Suspended pigment in a standing film is stirred by a
slow, drifting curl-noise current, which is what marbles pigment laid wet into
wet instead of only blurring it. The technique is sudoaquarelle's: the current
is added to the velocity that carries suspended pigment inside the advection
step (`sim::pass_advect`, `sim::swirl_faces`), never to the water, and it is
at full strength only in deep film. There is no transport pass of its own and
no substeps.

The current is the curl of a value-noise stream function sampled once per tick
at cell corners (`sim::swirl_stream_tick`): each face's flux is the difference
of its two corners, so every cell's fluxes cancel, and the two cells sharing a
face read the same two corners and agree on it. Where sudoaquarelle scales the
velocity by a smoothstep of the film depth, here the stream function itself is
tapered before it is differenced, to zero over about half an eddy from every
blocking cell (dry, film thinner than `swirl_depth`, or off the grid), using a
Chebyshev distance to the nearest one. Scaling the velocity would leave a
current that runs into the wet edge and stops there, emptying the cells it
leaves and piling pigment where it arrives; tapering the stream function turns
the current along the edge instead. Every corner of a blocking cell is zero,
so no face carries pigment into it and the edge is never drained.

Each face is clamped to `swirl::SWIRL_FACE_LIMIT` (half a cell per tick).
Below a `swirl_speed` of `SWIRL_FACE_LIMIT / SWIRL_FLUX_PER_SPEED` (about
`0.17`) the clamp never engages and the current is exactly divergence free.
The shipped `0.33` keeps every face away from the taper under the limit (the
untapered bound is `1.5` per unit speed, `0.495` here), so the clamp can only
engage in the half-eddy next to a blocking cell. A faster setting clamps the
fastest faces in the open film too, and a clamped current is no longer
divergence free: it gathers the suspended pigment where it converges and
thins it where it parts, which at `1.0` broke a flat wash into blotches and
specks (`avatar-wash`, the far ridge of `distant-mountains`). sudoaquarelle's
own current is slow, about a tenth of a texel a step, and never clamped.

**Pigment conservation.** The advection step is a gather: each wet cell keeps
a share of its own suspended pigment and takes a share of each neighbour's.
The shares a cell gives away (flow, swirl and diffusion) can add up to more
than one, so `sim::pass_pigment_share` first works out, per cell, the factor
that scales them back to exactly one when they do; a cell applies its own
factor to what it keeps and each neighbour's factor to what it takes. What one
cell gives is then exactly what its neighbours take, and no cell gives more
than it holds, so the step is a redistribution: suspended pigment is conserved
to `f32` rounding (the tests hold it to `1e-6` relative over 40 ticks) and
never goes negative, with no clamp. Transfer moves pigment only between a
cell's own suspended and deposited amounts, and drying deposits all of it, so
the total a scene was given is the total on the dried sheet. Pigment has no
upper clamp: a rim keeps whatever the flow carried to it. This limiter is this
engine's own rule; Curtis moves pigment with unclamped face fluxes and
sudoaquarelle with a gather that does not conserve. On the GPU the two cells
of a face evaluate the same expression on the same inputs, which a driver may
contract differently at the two sites, so conservation there is to rounding
rather than bit exact. Water is not conserved by design: the edge drain,
evaporation and absorption remove it.

## Numerical limits (`domain::sim`)

| Limit | Value | Why |
|---|---|---|
| `DT` | `1` per tick | fixed timestep; determinism |
| max velocity | `0.45` cells/tick | keeps `|u| + |v| < 1` so upwind advection never drains a cell |
| swirl face flux | clamped to `0.5` cells per face per tick (`swirl::SWIRL_FACE_LIMIT`); `swirl_speed` clamped to `SWIRL_MAX_SPEED` | half a cell is where first-order upwind transport smears least per cell travelled; it shapes the current and is not a stability bound, which the pigment share limiter provides |
| viscosity | `0.1` | explicit Laplacian weight; keep `<= 0.25` |
| pigment diffusion | `0.05` | divided by four per neighbour; keep `<= 1.0` |
| water diffusion | `0.1` | same |
| `slope_gain` | `0.6` (paper) | a still puddle's depth varies as `slope_gain / pressure_gain = 1x` the paper height (pooling) |
| `pressure_gain` | `0.6` (depth) | same; it is the gain on the depth gradient in Curtis's UpdateVelocities, and sets how hard the edge drain's depth deficit pulls the wash outward to the rim. Past about `0.6` the CPU and GPU ports drift apart by more than the parity tests allow (rounding amplified by the stiffer coupling) |
| `drag` | `0.02` | |
| divergence relaxation | fixed **8** Jacobi iterations | not a tolerance, so CPU and GPU do identical work |
| edge drain | `eta * (1 - M_blurred) * clamp(p / DRAIN_DEPTH, DRAIN_MIN, DRAIN_MAX) * (1.5 - h)` with `eta = 0.1`, `DRAIN_DEPTH = 0.5`, clamp `[0.15, 2.0]`; `M_blurred` is the wet mask box-blurred over `blur_radius = 2` cells | pooled water at the boundary drains harder than a thin film on a high spot, varying the dried rim's weight. The blur radius sets the rim's width: the drain acts only within that many cells of the boundary, so 2 concentrates the pigment into a crisp line one to two cells wide where a wider blur spread the same pigment into a soft band that did not read as a dried edge |
| stroke water | `water * coverage * (1 + 0.5 * (0.5 - h) * 2)` | never negative |
| clamps | water depth `<= 8.0` (`MAX_WATER_DEPTH`); pigment none | pigment is conserved rather than clamped (see "Pigment conservation"), so a drying rim keeps all the pigment the flow concentrates there |

The stability sweep test runs 500 ticks at parameter extremes and asserts
finiteness, non-negative pigment and that the pigment total is unchanged. Documented deviations from Curtis (collocated
velocities, advected water depth, depth-weighted pigment diffusion, no capillary
destination threshold, depth- and height-scaled edge drain, paper-modulated
stroke water, standing-water swirl) are listed in the `domain::sim` module doc.

Measured behaviour on the reference: a wet-on-dry disc ends with deposited
pigment heavier in the rim band than at the centre (edge darkening, asserted
`> 1.15x`); the same brush into a pre-wetted area spreads its 90 % pigment
radius `> 1.3x` further.

## Deposition and lift (`sim::pass_transfer`)

A deep film is not inert. Besides the settle rule, which makes a thinning film
deposit hard, each pigment keeps leaving the water while the cell is wet: by
`density` (heavy pigment drops out of standing water, `wet_settle`) and by
`staining_power` independent of density (a dye-like pigment adsorbs onto the
fibres, `stain_bite`). So the outward flow to a drying rim carries only what
has not already settled, and a staining wash keeps colour in its centre while a
sedimentary one gives more of it to the rim. Both are small beside the
thinning-film term (`wet_settle = 0.1`, `stain_bite = 0.4` against
`dry_deposition`), the proportion sudoaquarelle uses (a wet bite of
`0.09 density + 0.12 staining` against a drying term of `9`): pigment mostly
stays suspended while the film is deep, travels with Curtis's outward flow,
and settles hard where the film thins, which is what loads the rim. Flow speed reduces deposition
(`carry`, weaker for denser pigment), so moving water keeps pigment in
suspension and strands it where the water slows. Lift needs water: it scales
with the wet fraction and grows with flow speed from a still-water share
(`lift_still`), still divided by `staining_power` as in Curtis.
