//! Sub-grid convection in standing water: the curl of a drifting value-noise
//! stream function, added to the velocity that carries suspended pigment
//! (never the water) in `sim::pass_advect`. The technique is sudoaquarelle's:
//! a slow curl-noise current on the pigment alone, at full strength in deep
//! film and absent from thin film and dry paper. The curl of any scalar field
//! is divergence free, so it stirs pigment into tendrils without piling it
//! up.
//!
//! Everything per corner is integer hashing, `floor` and correctly rounded
//! `f32` addition and multiplication; every division is done once on the host
//! in [`Geometry`] and handed to the shader through the uniform. The WGSL
//! mirror in `flow.wgsl` therefore computes the same stream function up to
//! whatever multiply-add contraction the GPU driver applies. On either
//! backend it is a pure function of (corner, tick, seed), so a checkpoint
//! replay reproduces it exactly.

use super::scene::isotropic_scale;

/// Width of the taper that brings the stream function to zero at the edge
/// of the swirling region, as a share of one noise lattice cell. The edge
/// current along the taper scales with the stream function's drop across
/// it, so a taper much narrower than an eddy would run the edge several
/// times faster than the interior; at half a lattice cell the two are
/// comparable.
pub const SWIRL_TAPER: f32 = 0.5;

/// Drift along `y` per unit along `x`: an off-lattice direction, so the
/// field never repeats with the lattice period as it slides.
pub const SWIRL_DRIFT_SKEW: f32 = 0.618;

/// Most a face may carry per tick, in cells. Half a cell is where first-order
/// upwind transport smears least per cell travelled. It is a clamp on the
/// current, not a stability bound: `sim::pass_pigment_share` keeps a cell
/// from giving away more than it holds whatever its faces ask for. Where the
/// clamp engages the current is no longer divergence free there.
pub const SWIRL_FACE_LIMIT: f32 = 0.5;

/// Largest face flux per unit of `swirl_speed`. A face flux is
/// `T_a S_a - T_b S_b = T_a (S_a - S_b) + S_b (T_a - T_b)` over its two
/// corners, with taper `T <= 1` and centred noise `S`:
///
/// - `|S_a - S_b|` is at most the noise's steepest slope (`1.5` per lattice
///   cell) times one cell's lattice step, which works out to the speed over
///   the axis's isotropic factor (`>= 1`): at most `1.5`.
/// - `|S| <= 0.5 * scale`, and `T` is a smoothstep (slope `<= 1.5`) of a
///   distance that changes by at most `1 / (radius + 1)` per cell, where
///   `radius + 1` exceeds one taper width in cells: at most
///   `0.75 / SWIRL_TAPER`.
///
/// So below a speed of `SWIRL_FACE_LIMIT / SWIRL_FLUX_PER_SPEED` the clamp
/// never engages.
pub const SWIRL_FLUX_PER_SPEED: f32 = 1.5 + 0.75 / SWIRL_TAPER;

/// Largest `swirl_speed` used; a faster setting is clamped to it so the
/// stream function stays finite. Far past the face limit either way.
pub const SWIRL_MAX_SPEED: f32 = 64.0;

/// Per-scene swirl constants, computed once on the host from the grid size,
/// aspect and parameters and shared by both backends.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Geometry {
    /// Taper radii in cells along `x` and `y`: one [`SWIRL_TAPER`] width in
    /// the isotropic metric, at least one cell.
    pub radius_x: u32,
    pub radius_y: u32,
    /// `1 / (radius + 1)`: the normalised distance one cell step is worth.
    pub inv_x: f32,
    pub inv_y: f32,
    /// Noise lattice cells per grid cell along `x` and `y`.
    pub step_x: f32,
    pub step_y: f32,
    /// Stream-function scale, in cells per tick per unit noise; `0` when the
    /// swirl is off.
    pub scale: f32,
}

impl Geometry {
    /// `speed` is clamped to `0..=`[`SWIRL_MAX_SPEED`].
    pub fn new(size: u32, aspect: f32, speed: f32, frequency: f32) -> Geometry {
        let (ax, ay) = isotropic_scale(aspect);
        let f = frequency.max(1e-3);
        let size_f = size as f32;
        let radius = |a: f32| ((size_f / a * SWIRL_TAPER / f) as u32).max(1);
        let (radius_x, radius_y) = (radius(ax), radius(ay));
        // A NaN speed is off rather than passed on.
        let speed = if speed.is_nan() {
            0.0
        } else {
            speed.clamp(0.0, SWIRL_MAX_SPEED)
        };
        Geometry {
            radius_x,
            radius_y,
            inv_x: 1.0 / (radius_x + 1) as f32,
            inv_y: 1.0 / (radius_y + 1) as f32,
            step_x: ax * f / size_f,
            step_y: ay * f / size_f,
            scale: speed * size_f / (f * ax * ay),
        }
    }
}

/// Lattice value in `[0, 1)` for integer point `(x, y)`; a lowbias32-style
/// integer mix, identical in WGSL `u32` arithmetic.
#[inline]
pub fn lattice(x: i32, y: i32, seed: u32) -> f32 {
    let mut h = (x as u32).wrapping_mul(0x8DA6_B343)
        ^ (y as u32).wrapping_mul(0xD816_3841)
        ^ seed.wrapping_mul(0xCB1A_B31F);
    h ^= h >> 16;
    h = h.wrapping_mul(0x7FEB_352D);
    h ^= h >> 15;
    h = h.wrapping_mul(0x846C_A68B);
    h ^= h >> 16;
    (h >> 8) as f32 * (1.0 / 16_777_216.0)
}

/// Smoothstep-interpolated value noise at `(qx, qy)`, in `[0, 1)`.
#[inline]
pub fn value_noise(qx: f32, qy: f32, seed: u32) -> f32 {
    let fx = qx.floor();
    let fy = qy.floor();
    let ix = fx as i32;
    let iy = fy as i32;
    let tx = qx - fx;
    let ty = qy - fy;
    let sx = tx * tx * (3.0 - 2.0 * tx);
    let sy = ty * ty * (3.0 - 2.0 * ty);
    let a = lattice(ix, iy, seed);
    let b = lattice(ix + 1, iy, seed);
    let c = lattice(ix, iy + 1, seed);
    let d = lattice(ix + 1, iy + 1, seed);
    a + (b - a) * sx + (c - a) * sy + (a - b - c + d) * sx * sy
}

/// Untapered, centred stream function at cell corner `(cx, cy)` (corner
/// `(x, y)` is the top-left of cell `(x, y)`). A face's flux is the
/// difference of its two corners.
#[inline]
pub fn stream(cx: u32, cy: u32, geo: &Geometry, tick: u32, seed: u32, drift: f32) -> f32 {
    let t = tick as f32 * drift;
    let n = value_noise(
        cx as f32 * geo.step_x + t,
        cy as f32 * geo.step_y + t * SWIRL_DRIFT_SKEW,
        seed,
    );
    geo.scale * (n - 0.5)
}

/// Face fluxes of one cell from its four corner stream values, top-left,
/// top-right, bottom-left, bottom-right: `(left, right, up, down)`, positive
/// along `+x` for the vertical faces and `+y` for the horizontal ones.
#[inline]
pub fn face_fluxes(tl: f32, tr: f32, bl: f32, br: f32) -> [f32; 4] {
    [bl - tl, br - tr, -(tr - tl), -(br - bl)]
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn eddies_are_round_after_the_stretch() {
        // On a 4:1 grid an x cell spans four times the isotropic distance a
        // y cell does. Isotropic speed along x is the vertical-face flux (a
        // corner difference along y) times that span; along y, the
        // horizontal-face flux (a difference along x) times one.
        let geo = Geometry::new(400, 4.0, 1.0, 6.0);
        let psi = |x, y| stream(x, y, &geo, 0, 3, 0.0);
        let (mut along_x, mut along_y) = (0.0, 0.0);
        for y in 0..200 {
            for x in 0..200 {
                along_x += (psi(x, y + 1) - psi(x, y)).abs() * 4.0;
                along_y += (psi(x + 1, y) - psi(x, y)).abs();
            }
        }
        let ratio = along_x / along_y;
        assert!(
            (ratio - 1.0).abs() < 0.25,
            "isotropic x/y speed ratio {ratio}"
        );
    }

    #[test]
    fn a_zero_frequency_stays_finite() {
        let geo = Geometry::new(128, 1.0, 0.8, 0.0);
        assert!(stream(5, 9, &geo, 3, 1, 0.004).is_finite());
    }

    #[test]
    fn any_speed_gives_a_finite_stream_function() {
        for speed in [0.0, 0.05, 3.0, 1e6, f32::INFINITY, f32::NAN, -1.0] {
            let geo = Geometry::new(256, 0.25, speed, 8.0);
            assert!(geo.scale.is_finite() && geo.scale >= 0.0, "speed {speed}");
            assert!(stream(7, 3, &geo, 11, 1, 0.004).is_finite());
        }
        assert_eq!(Geometry::new(256, 1.0, 0.0, 8.0).scale, 0.0);
        // A 12-cell grid's taper radius rounds below one cell and is raised
        // to it.
        let tiny = Geometry::new(12, 1.0, 1.0, 8.0);
        assert_eq!((tiny.radius_x, tiny.radius_y), (1, 1), "max(1) binds");
    }

    #[test]
    fn untapered_faces_stay_within_the_bound_and_cancel_around_a_cell() {
        // Aspects either side of square. Without a taper only the first term
        // of SWIRL_FLUX_PER_SPEED applies: 1.5 per unit speed.
        for (size, aspect) in [(256u32, 1.0), (256, 0.25), (256, 4.0)] {
            let speed = 0.3;
            let geo = Geometry::new(size, aspect, speed, 8.0);
            for y in (0..size).step_by(7) {
                for x in (0..size).step_by(5) {
                    let c = |cx, cy| stream(cx, cy, &geo, 9, 2, 0.004);
                    let faces = face_fluxes(c(x, y), c(x + 1, y), c(x, y + 1), c(x + 1, y + 1));
                    for f in faces {
                        assert!(f.abs() <= 1.5 * speed + 1e-4, "face {f} at {aspect}");
                    }
                    // Corner differences: what enters a cell leaves it.
                    let [l, r, u, d] = faces;
                    assert!((r - l + d - u).abs() < 1e-4, "divergence at ({x}, {y})");
                }
            }
        }
    }
}
