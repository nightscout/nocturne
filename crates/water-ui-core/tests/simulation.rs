use water_ui_core::domain::paint;
use water_ui_core::domain::sim::{self, PigmentCoefficients, Scratch, SimParams};
use water_ui_core::domain::swirl;
use water_ui_core::domain::{
    BrushStroke, Operation, Palette, Paper, PaperField, Point, RadiusProfile, Seed, SimulationGrid,
    StrokeSpan, WaterStroke,
};

const N: u32 = 96;

fn fresh(seed: Seed) -> (SimulationGrid, Vec<PigmentCoefficients>) {
    let palette = Palette::moonlight();
    let field = PaperField::generate(&Paper::cold_press(seed), N, N);
    (
        SimulationGrid::new(&field, palette.len()),
        PigmentCoefficients::from_palette(&palette),
    )
}

fn disc(radius: f32, concentration: f32, water: f32) -> Operation {
    Operation::Brush(BrushStroke {
        path: vec![Point::new(0.5, 0.5)],
        radius: RadiusProfile::uniform(radius),
        pigment: 0,
        concentration,
        water,
        softness: 0.2,
        span: StrokeSpan::FULL,
    })
}

fn run(grid: &mut SimulationGrid, coef: &[PigmentCoefficients], params: &SimParams, ticks: u32) {
    let mut scratch = Scratch::for_grid(grid);
    for _ in 0..ticks {
        sim::step(grid, coef, params, &mut scratch);
    }
}

/// Suspended plus deposited pigment over the sheet, summed in `f64` so the
/// sum itself does not round.
fn total_pigment(grid: &SimulationGrid) -> f64 {
    grid.pigments_in_water
        .iter()
        .chain(&grid.pigments_deposited)
        .map(|&v| v as f64)
        .sum()
}

fn wet_cell_count(grid: &SimulationGrid) -> usize {
    grid.wet.iter().filter(|&&w| w > 0.0).count()
}

#[test]
fn a_drying_sheet_reaches_dry_instead_of_an_equilibrium() {
    let params = SimParams::default();
    for rate in [0.65, 3.0] {
        let (mut grid, coef) = fresh(Seed(41));
        let w = grid.width as usize;
        let (x0, x1, y0, y1) = (w / 3, 2 * w / 3, w / 3, 2 * w / 3);
        for y in y0..y1 {
            for x in x0..x1 {
                let i = y * w + x;
                grid.wet[i] = 1.0;
                grid.pressure[i] = 1.0;
                grid.saturation[i] = 0.8;
                grid.capacity[i] = 1.0;
                grid.pigments_in_water[i] = 0.5;
            }
        }
        assert!(grid.total_water() > 0.0);
        sim::apply(&mut grid, &Operation::Dry { rate }, &params, Seed(41));
        run(&mut grid, &coef, &params, 600);
        assert_eq!(
            grid.total_water(),
            0.0,
            "water must leave, not plateau (rate {rate})"
        );
        assert_eq!(
            wet_cell_count(&grid),
            0,
            "the sheet must finish drying (rate {rate})"
        );
    }
}

#[test]
fn absorption_moves_water_from_the_film_to_the_fibres() {
    let params = SimParams {
        evaporation: 0.0,
        ..Default::default()
    };
    let (mut grid, coef) = fresh(Seed(44));
    let i = grid.index(48, 48);
    grid.wet[i] = 1.0;
    grid.capacity[i] = 1.0;
    grid.pressure[i] = 0.5;
    grid.saturation[i] = 0.5;
    let film_before = grid.pressure[i];
    let fibres_before = grid.saturation[i];
    sim::pass_transfer(&mut grid, &coef, &params);
    let film_gave = film_before - grid.pressure[i];
    let fibres_got = grid.saturation[i] - fibres_before;
    assert!(
        (film_gave - fibres_got).abs() < 1e-6,
        "film gave {film_gave}, fibres gained {fibres_got}"
    );
    assert!(
        film_gave > 0.0 && film_gave <= params.capillary_absorb + 1e-5,
        "a film thicker than capillary_absorb gives only capillary_absorb, gave {film_gave}"
    );

    let (mut grid, coef) = fresh(Seed(45));
    let i = grid.index(48, 48);
    grid.wet[i] = 1.0;
    grid.capacity[i] = 1.0;
    grid.pressure[i] = 0.001;
    grid.saturation[i] = 0.5;
    let film_before = grid.pressure[i];
    let fibres_before = grid.saturation[i];
    sim::pass_transfer(&mut grid, &coef, &params);
    let film_gave = film_before - grid.pressure[i];
    let fibres_got = grid.saturation[i] - fibres_before;
    assert!(
        (film_gave - fibres_got).abs() < 1e-6,
        "a film thinner than capillary_absorb gives only what it has: gave {film_gave}, gained {fibres_got}"
    );
    assert!(
        (film_gave - film_before).abs() < 1e-6,
        "gave {film_gave} of {film_before}"
    );
}

#[test]
fn a_blooming_cell_takes_its_water_from_the_paper() {
    let params = SimParams {
        capillary_rate: 0.0,
        capillary_dry: 0.0,
        ..Default::default()
    };
    let (mut grid, _) = fresh(Seed(46));
    let i = grid.index(48, 48);
    grid.capacity[i] = 1.0;
    grid.saturation[i] = 0.7;
    grid.wet[i] = 0.0;
    let mut out_s = vec![0.0; grid.cell_count()];
    sim::pass_capillary(&mut grid, &params, &mut out_s);
    assert_eq!(grid.wet[i], 1.0, "a cell that crosses sigma must bloom");
    let gained = grid.pressure[i];
    let lost = 0.7 - out_s[i];
    assert!(
        (gained - lost).abs() < 1e-6,
        "pressure gained {gained}, saturation lost {lost}"
    );
    assert_eq!(
        gained, params.capillary_seep,
        "a cell with plenty of fibres takes the full seep"
    );
}

#[test]
fn capillary_blooms_still_fire_while_the_sheet_is_drying() {
    let params = SimParams {
        capillary_rate: 0.0,
        capillary_dry: 0.0,
        ..Default::default()
    };
    let (mut grid, _) = fresh(Seed(43));
    for c in grid.capacity.iter_mut() {
        *c = 1.0;
    }
    for s in grid.saturation.iter_mut() {
        *s = 0.61;
    }
    grid.dry_rate = 3.0;
    let saturation_before: f32 = grid.saturation.iter().sum();
    let mut out_s = vec![0.0; grid.cell_count()];
    sim::pass_capillary(&mut grid, &params, &mut out_s);
    let blooms = wet_cell_count(&grid);
    assert!(
        blooms > 0,
        "a drying sheet may still bloom: backruns are real watercolour, and a bloom now costs the fibres its water"
    );
    let water_after: f32 = grid.pressure.iter().sum::<f32>() + out_s.iter().sum::<f32>();
    let error = (saturation_before - water_after).abs();
    assert!(
        error < 0.001 * saturation_before,
        "the bloomed film came out of the fibres: water conserved to {error} of {saturation_before}"
    );
}

#[test]
fn fibres_under_a_wet_cell_dry_more_slowly_than_bare_paper() {
    let params = SimParams::default();
    let (mut grid, _) = fresh(Seed(42));
    for c in grid.capacity.iter_mut() {
        *c = 1.0;
    }
    for s in grid.saturation.iter_mut() {
        *s = 1.0;
    }
    let dry_cell = 0;
    let wet_cell = grid.cell_count() - 1;
    grid.wet[wet_cell] = 1.0;
    grid.dry_rate = 2.0;
    let mut out_s = vec![0.0; grid.cell_count()];
    sim::pass_capillary(&mut grid, &params, &mut out_s);
    assert!(
        out_s[wet_cell] > out_s[dry_cell],
        "wet cell {} should keep more water than bare paper {}",
        out_s[wet_cell],
        out_s[dry_cell]
    );
    assert!(out_s[dry_cell] < 1.0, "bare paper must give its water up");
}

#[test]
fn same_seed_is_bit_identical_and_different_seed_differs() {
    let params = SimParams::default();
    let mut runs = Vec::new();
    for seed in [Seed(11), Seed(11), Seed(12)] {
        let (mut grid, coef) = fresh(seed);
        sim::apply(&mut grid, &disc(0.2, 0.6, 1.0), &params, seed);
        run(&mut grid, &coef, &params, 120);
        runs.push(grid);
    }
    assert_eq!(runs[0], runs[1]);
    assert_ne!(runs[0].pigments_deposited, runs[2].pigments_deposited);
}

#[test]
fn stability_sweep_stays_finite_and_bounded_and_keeps_its_pigment() {
    let mut extremes = Vec::new();
    for (i, scale) in [0.0f32, 0.5, 1.0].into_iter().enumerate() {
        let p = SimParams {
            slope_gain: 3.0 * scale,
            pressure_gain: 1.5 * scale,
            viscosity: 0.25 * scale,
            drag: scale,
            pigment_diffusion: scale,
            water_diffusion: scale,
            flow_outward_eta: 0.2 * scale,
            deposition_rate: 0.5 * scale,
            lift_rate: 0.5 * scale,
            dry_deposition: 10.0 * scale,
            capillary_absorb: 0.5 * scale,
            capillary_rate: scale,
            capillary_seep: 2.0 * scale,
            capillary_sigma: 0.05 + 0.9 * (1.0 - scale),
            evaporation: if i == 0 { 0.0 } else { 0.05 * scale },
            ..Default::default()
        };
        extremes.push(p);
    }
    for params in extremes {
        let (mut grid, coef) = fresh(Seed(5));
        sim::apply(&mut grid, &disc(0.3, 4.0, 4.0), &params, Seed(5));
        sim::apply(
            &mut grid,
            &Operation::Water(WaterStroke {
                path: vec![Point::new(0.2, 0.2), Point::new(0.8, 0.9)],
                radius: RadiusProfile::uniform(0.15),
                water: 4.0,
                softness: 1.0,
                span: StrokeSpan::FULL,
            }),
            &params,
            Seed(6),
        );
        let loaded = total_pigment(&grid);
        run(&mut grid, &coef, &params, 500);
        assert!(grid.is_finite(), "non-finite state for {params:?}");
        for &p in &grid.pressure {
            assert!((0.0..=sim::MAX_WATER_DEPTH).contains(&p));
        }
        // Pigment has no per-cell cap: a cell holds what the flow brings it,
        // so the bound is on the sheet's total, which no step may change.
        for &g in grid
            .pigments_in_water
            .iter()
            .chain(&grid.pigments_deposited)
        {
            assert!(g >= 0.0, "negative pigment {g}");
        }
        let kept = total_pigment(&grid);
        assert!(
            ((kept - loaded) / loaded).abs() < 1e-5,
            "pigment {loaded} -> {kept} for {params:?}"
        );
        for (&u, &v) in grid.velocity_u.iter().zip(&grid.velocity_v) {
            assert!(u.abs() <= params.max_velocity && v.abs() <= params.max_velocity);
        }
    }
}

fn radial_profile(grid: &SimulationGrid, pigment: usize) -> Vec<(f32, f32)> {
    let n = grid.cell_count();
    let c = (N as f32 - 1.0) / 2.0;
    (0..n)
        .map(|i| {
            let x = (i % N as usize) as f32 - c;
            let y = (i / N as usize) as f32 - c;
            let r = (x * x + y * y).sqrt() / N as f32;
            (r, grid.pigments_deposited[pigment * n + i])
        })
        .collect()
}

fn mean_in(profile: &[(f32, f32)], lo: f32, hi: f32) -> f32 {
    let vals: Vec<f32> = profile
        .iter()
        .filter(|(r, _)| *r >= lo && *r < hi)
        .map(|(_, d)| *d)
        .collect();
    vals.iter().sum::<f32>() / vals.len().max(1) as f32
}

#[test]
fn wet_on_dry_darkens_the_edge() {
    let params = SimParams::default();
    let (mut grid, coef) = fresh(Seed(21));
    sim::apply(&mut grid, &disc(0.25, 0.4, 1.0), &params, Seed(21));
    run(&mut grid, &coef, &params, 600);
    sim::dry_all(&mut grid);
    let profile = radial_profile(&grid, 0);
    let centre = mean_in(&profile, 0.0, 0.1);
    let edge = mean_in(&profile, 0.16, 0.24);
    eprintln!("edge {edge} centre {centre}");
    assert!(
        edge > centre * 1.15,
        "edge {edge} should exceed centre {centre} by 15%"
    );
}

/// Dries a wet-on-dry disc of one pigment and returns the grid with the
/// pigment total it was loaded with.
fn dried_disc(coef: PigmentCoefficients, concentration: f32) -> (SimulationGrid, f32) {
    let params = SimParams::default();
    let field = PaperField::generate(&Paper::cold_press(Seed(21)), N, N);
    let mut grid = SimulationGrid::new(&field, 1);
    sim::apply(
        &mut grid,
        &disc(0.25, concentration, 1.0),
        &params,
        Seed(21),
    );
    let loaded = grid.total_pigment();
    run(&mut grid, &[coef], &params, 600);
    sim::dry_all(&mut grid);
    (grid, loaded)
}

fn centre_to_rim(grid: &SimulationGrid) -> f32 {
    let profile = radial_profile(grid, 0);
    mean_in(&profile, 0.0, 0.1) / mean_in(&profile, 0.16, 0.24)
}

#[test]
fn a_staining_pigment_keeps_its_wash_centre() {
    let with = |staining_power| PigmentCoefficients {
        density: 0.6,
        staining_power,
        granulation: 0.3,
    };
    let staining = centre_to_rim(&dried_disc(with(0.9), 0.48).0);
    let sedimentary = centre_to_rim(&dried_disc(with(0.3), 0.48).0);
    eprintln!("centre/rim staining {staining} sedimentary {sedimentary}");
    assert!(
        staining >= 0.6,
        "a staining wash centre should keep 60% of its rim density, kept {staining}"
    );
    // The bite is a small share of the settling by design: pigment has to
    // stay in the film long enough to reach the rim, so the two washes
    // differ by a few hundredths of their rim density, not by tenths.
    assert!(
        staining > sedimentary + 0.04,
        "staining {staining} should hold its centre better than sedimentary {sedimentary}"
    );
}

#[test]
fn a_full_load_dries_without_losing_pigment_at_the_rim() {
    let (grid, loaded) = dried_disc(
        PigmentCoefficients {
            density: 0.6,
            staining_power: 0.6,
            granulation: 0.3,
        },
        1.0,
    );
    let kept = grid.total_pigment() / loaded;
    assert!(
        kept > 0.995,
        "the dried rim should hold the pigment it concentrates, kept {kept}"
    );
}

fn pigment_radius_90(grid: &SimulationGrid) -> f32 {
    let n = grid.cell_count();
    let c = (N as f32 - 1.0) / 2.0;
    let mut by_r: Vec<(f32, f32)> = (0..n)
        .map(|i| {
            let x = (i % N as usize) as f32 - c;
            let y = (i / N as usize) as f32 - c;
            let total = grid.pigments_deposited[i] + grid.pigments_in_water[i];
            ((x * x + y * y).sqrt() / N as f32, total)
        })
        .collect();
    by_r.sort_by(|a, b| a.0.total_cmp(&b.0));
    let total: f32 = by_r.iter().map(|(_, t)| t).sum();
    let mut acc = 0.0;
    for (r, t) in by_r {
        acc += t;
        if acc >= total * 0.9 {
            return r;
        }
    }
    1.0
}

#[test]
fn wet_on_wet_spreads_further_than_wet_on_dry() {
    let params = SimParams::default();
    let (mut dry, coef) = fresh(Seed(31));
    sim::apply(&mut dry, &disc(0.08, 0.6, 0.6), &params, Seed(31));
    run(&mut dry, &coef, &params, 80);

    let (mut wet, coef) = fresh(Seed(31));
    sim::apply(
        &mut wet,
        &Operation::Water(WaterStroke {
            path: vec![Point::new(0.5, 0.5)],
            radius: RadiusProfile::uniform(0.3),
            water: 1.0,
            softness: 0.3,
            span: StrokeSpan::FULL,
        }),
        &params,
        Seed(31),
    );
    sim::apply(&mut wet, &disc(0.08, 0.6, 0.6), &params, Seed(31));
    run(&mut wet, &coef, &params, 80);

    let r_dry = pigment_radius_90(&dry);
    let r_wet = pigment_radius_90(&wet);
    assert!(r_wet > r_dry * 1.3, "wet {r_wet} vs dry {r_dry}");
}

/// The centroid of suspended pigment, in normalised coordinates.
fn pigment_centroid(grid: &SimulationGrid, pigment: usize) -> (f32, f32) {
    let n = grid.cell_count();
    let (w, h) = (grid.width as usize, grid.height as usize);
    let (mut sx, mut sy, mut total) = (0.0f64, 0.0f64, 0.0f64);
    for i in 0..n {
        let g = grid.pigments_in_water[pigment * n + i] as f64;
        if g <= 0.0 {
            continue;
        }
        sx += g * ((i % w) as f64 + 0.5) / w as f64;
        sy += g * ((i / w) as f64 + 0.5) / h as f64;
        total += g;
    }
    if total <= 0.0 {
        (0.5, 0.5)
    } else {
        ((sx / total) as f32, (sy / total) as f32)
    }
}

fn sweep(from: (f32, f32), to: (f32, f32), radius: f32) -> Operation {
    Operation::Brush(BrushStroke {
        path: vec![Point::new(from.0, from.1), Point::new(to.0, to.1)],
        radius: RadiusProfile::uniform(radius),
        pigment: 0,
        concentration: 0.6,
        water: 0.9,
        softness: 0.3,
        span: StrokeSpan::FULL,
    })
}

fn without_flow(params: &SimParams) -> SimParams {
    SimParams {
        flow: paint::FlowParams {
            kick: 0.0,
            kick_max: 0.0,
            splat_out: 0.0,
        },
        ..*params
    }
}

/// A brush that was moving leaves paint that is still moving. The mark must
/// drift the way the tip went — and not so far that it leaves where it was
/// laid, which would take an artwork off its stencil.
#[test]
fn the_kick_carries_paint_the_way_the_brush_travelled() {
    let params = SimParams::default();
    let radius = 0.06;
    let stroke = sweep((0.25, 0.5), (0.75, 0.5), radius);

    let drift = |p: &SimParams| {
        let (mut grid, coef) = fresh(Seed(9));
        sim::apply(&mut grid, &stroke, p, Seed(1));
        run(&mut grid, &coef, p, 30);
        pigment_centroid(&grid, 0).0
    };
    let kicked = drift(&params);
    let still = drift(&without_flow(&params));
    let moved = kicked - still;

    assert!(
        moved > radius * 0.1,
        "the kick moved the mark {moved:.4}, less than a tenth of the brush ({radius})"
    );
    assert!(
        moved < radius,
        "the kick carried the mark {moved:.4} off where it was laid, more than the \
         brush's own radius ({radius}); an artwork would leave its stencil"
    );
}

/// Mean distance of the sheet's water from the grid centre, weighted by depth.
fn water_radius(grid: &SimulationGrid) -> f32 {
    let c = (N as f32 - 1.0) / 2.0;
    let (mut moment, mut total) = (0.0, 0.0);
    for (i, &p) in grid.pressure.iter().enumerate() {
        let x = (i % N as usize) as f32 - c;
        let y = (i / N as usize) as f32 - c;
        moment += p * (x * x + y * y).sqrt();
        total += p;
    }
    moment / total.max(1e-9)
}

/// A dab has no direction, only an outward push, so it must stay put while
/// its water moves out towards the rim. The wet boundary is hard, so the
/// push shows in where the water sits, not in how many cells are wet. The
/// pressure flow levels it within about ten ticks, so it is read at its
/// peak, a few ticks in.
#[test]
fn a_dab_is_pushed_outward_but_not_along() {
    let params = SimParams::default();
    let still = without_flow(&params);
    let dab = disc(0.08, 0.6, 0.9);
    let cell = 1.0 / N as f32;
    let after = |p: &SimParams, ticks: u32| {
        let (mut grid, coef) = fresh(Seed(9));
        sim::apply(&mut grid, &dab, p, Seed(1));
        run(&mut grid, &coef, p, ticks);
        grid
    };

    let (cx, cy) = pigment_centroid(&after(&params, 30), 0);
    let (sx, sy) = pigment_centroid(&after(&still, 30), 0);
    assert!(
        (cx - sx).abs() < cell && (cy - sy).abs() < cell,
        "a dab drifted to ({cx:.4}, {cy:.4}) from ({sx:.4}, {sy:.4})"
    );

    let pushed = water_radius(&after(&params, 4));
    let unpushed = water_radius(&after(&still, 4));
    assert!(
        pushed > unpushed * 1.005,
        "the landing water did not push outward: mean water radius {pushed} against {unpushed}"
    );
}

/// Injected velocity must not escape the bound the advection relies on.
#[test]
fn injected_flow_stays_inside_the_speed_bound() {
    let params = SimParams::default();
    let (mut grid, coef) = fresh(Seed(9));
    // A sweep from corner to corner: the longest chord an artwork can ask
    // for, so the kick is at its cap.
    sim::apply(
        &mut grid,
        &sweep((0.02, 0.02), (0.98, 0.98), 0.1),
        &params,
        Seed(1),
    );
    run(&mut grid, &coef, &params, 30);
    for (u, v) in grid.velocity_u.iter().zip(&grid.velocity_v) {
        assert!(u.is_finite() && v.is_finite(), "velocity went non-finite");
        assert!(
            u.abs() <= params.max_velocity + 1e-4 && v.abs() <= params.max_velocity + 1e-4,
            "velocity ({u}, {v}) escaped the bound {}",
            params.max_velocity
        );
    }
}

/// Transfer params with evaporation and absorption off, so one
/// `pass_transfer` tick changes a cell only by deposition and lift.
fn transfer_only() -> SimParams {
    SimParams {
        evaporation: 0.0,
        capillary_absorb: 0.0,
        ..Default::default()
    }
}

fn coef(density: f32, staining_power: f32) -> PigmentCoefficients {
    PigmentCoefficients {
        density,
        staining_power,
        granulation: 0.0,
    }
}

/// One `pass_transfer` tick on a 4x4 grid whose cell 0 holds a film of depth
/// `p` moving at `(u, v)`, with suspended `g` and deposited `d`. Returns
/// `(settled, lifted)`: the deposit's gain when `d = 0` and its loss when
/// `g = 0`, so the two exchanges are read in isolation.
fn exchange(params: &SimParams, c: PigmentCoefficients, p: f32, u: f32, v: f32) -> (f32, f32) {
    let run_cell = |g: f32, d: f32| {
        let field = PaperField::generate(&Paper::cold_press(Seed(1)), 4, 4);
        let mut grid = SimulationGrid::new(&field, 1);
        grid.wet[0] = 1.0;
        grid.pressure[0] = p;
        grid.paper_height[0] = 0.5;
        grid.velocity_u[0] = u;
        grid.velocity_v[0] = v;
        grid.pigments_in_water[0] = g;
        grid.pigments_deposited[0] = d;
        sim::pass_transfer(&mut grid, &[c], params);
        grid.pigments_deposited[0]
    };
    (run_cell(1.0, 0.0), 0.5 - run_cell(0.0, 0.5))
}

#[test]
fn lift_needs_water() {
    let params = transfer_only();
    let fast = params.max_velocity;
    let (_, thin) = exchange(&params, coef(0.6, 0.5), params.wet_lo, fast, fast);
    assert_eq!(thin, 0.0, "a film at wet_lo lifts nothing, lifted {thin}");
    let (_, deep) = exchange(&params, coef(0.6, 0.5), 1.0, fast, fast);
    assert!(deep > 0.0, "a deep moving film lifts, lifted {deep}");

    let field = PaperField::generate(&Paper::cold_press(Seed(1)), 4, 4);
    let mut grid = SimulationGrid::new(&field, 1);
    grid.pigments_deposited[0] = 0.5;
    sim::pass_transfer(&mut grid, &[coef(0.6, 0.5)], &params);
    assert_eq!(grid.pigments_deposited[0], 0.5, "a dry cell is untouched");
}

#[test]
fn still_water_lifts_its_lift_still_share() {
    let params = transfer_only();
    let full = 1.0 / params.lift_flow_gain;
    let (_, still) = exchange(&params, coef(0.6, 0.5), 1.0, 0.0, 0.0);
    let (_, moving) = exchange(&params, coef(0.6, 0.5), 1.0, full, 0.0);
    assert!(
        moving > still,
        "flow lifts more: still {still} moving {moving}"
    );
    assert!(
        (still - params.lift_still * moving).abs() < 1e-6,
        "still lift {still} should be lift_still x full-flow lift {moving}"
    );
}

#[test]
fn fast_water_carries_light_pigment_further_than_dense() {
    let params = transfer_only();
    let fast = params.max_velocity;
    let kept = |density| {
        let (still, _) = exchange(&params, coef(density, 0.5), 1.0, 0.0, 0.0);
        let (moving, _) = exchange(&params, coef(density, 0.5), 1.0, fast, fast);
        moving / still
    };
    let (light, dense) = (kept(0.3), kept(0.9));
    for (name, k) in [("light", light), ("dense", dense)] {
        assert!(
            (sim::CARRY_MIN - 1e-6..1.0).contains(&k),
            "{name} pigment at max speed keeps {k} of its still deposition"
        );
    }
    assert!(
        dense > light,
        "dense pigment escapes the flow more: dense {dense} light {light}"
    );
}

#[test]
fn the_stain_bite_ignores_density_and_needs_water() {
    let params = SimParams {
        settle_base: 0.0,
        dry_deposition: 0.0,
        wet_settle: 0.0,
        ..transfer_only()
    };
    let (sparse, _) = exchange(&params, coef(0.2, 0.9), 1.0, 0.0, 0.0);
    let (heavy, _) = exchange(&params, coef(0.9, 0.9), 1.0, 0.0, 0.0);
    let (weak, _) = exchange(&params, coef(0.9, 0.3), 1.0, 0.0, 0.0);
    let (thin, _) = exchange(&params, coef(0.9, 0.9), params.wet_lo, 0.0, 0.0);
    assert!(sparse > 0.0, "a staining pigment bites a deep film");
    assert!(
        (sparse - heavy).abs() < 1e-7,
        "the bite is density-independent: {sparse} vs {heavy}"
    );
    assert!(weak < heavy, "a weaker stain bites less: {weak} vs {heavy}");
    assert_eq!(thin, 0.0, "no bite without a film, settled {thin}");
}

/// A standing film, held wet with `Dry { rate: 0 }`, with pigment `0` loaded
/// into its left half only, so the interface is the one place stirring shows.
fn standing_interface(params: &SimParams, ticks: u32) -> SimulationGrid {
    const S: u32 = 128;
    let palette = Palette::moonlight();
    let field = PaperField::generate(&Paper::cold_press(Seed(8)), S, S);
    let mut grid = SimulationGrid::new(&field, palette.len()).with_swirl_seed(Seed(8));
    let w = S as usize;
    let (lo, hi) = (w / 8, w - w / 8);
    for y in lo..hi {
        for x in lo..hi {
            let i = y * w + x;
            grid.wet[i] = 1.0;
            grid.pressure[i] = 0.6;
            grid.saturation[i] = 0.8;
            if x < w / 2 {
                grid.pigments_in_water[i] = 0.5;
            }
        }
    }
    sim::apply(&mut grid, &Operation::Dry { rate: 0.0 }, params, Seed(8));
    run(
        &mut grid,
        &PigmentCoefficients::from_palette(&palette),
        params,
        ticks,
    );
    grid
}

/// Pigment `0`, suspended plus deposited, per cell.
fn pigment_field(grid: &SimulationGrid) -> Vec<f32> {
    (0..grid.cell_count())
        .map(|i| grid.in_water(0, i) + grid.deposited(0, i))
        .collect()
}

/// Spread (standard deviation, cells) of where each row of the wash's
/// interior crosses half the loaded strength: `0` for a straight front, and
/// the reach of the fingers stirring pushes across it.
fn front_spread(field: &[f32], w: usize) -> f64 {
    let (lo, hi) = (w / 8 + 8, w - w / 8 - 8);
    let half = 0.5 * field[(w / 2) * w + w / 4];
    let fronts: Vec<f64> = (lo..hi)
        .map(|y| {
            let row = &field[y * w..(y + 1) * w];
            let mut x = w / 8;
            while x < w - w / 8 && row[x] >= half {
                x += 1;
            }
            x as f64
        })
        .collect();
    let mean = fronts.iter().sum::<f64>() / fronts.len() as f64;
    (fronts.iter().map(|f| (f - mean).powi(2)).sum::<f64>() / fronts.len() as f64).sqrt()
}

#[test]
fn standing_water_stirs_tendrils_without_moving_or_losing_pigment() {
    let on = SimParams::default();
    let off = SimParams {
        swirl_speed: 0.0,
        ..on
    };
    let w = 128;
    let start = pigment_field(&standing_interface(&on, 0));
    let stirred = pigment_field(&standing_interface(&on, 240));
    let still = pigment_field(&standing_interface(&off, 240));

    let loaded: f64 = start.iter().map(|&v| v as f64).sum();
    let kept: f64 = stirred.iter().map(|&v| v as f64).sum();
    let (e_on, e_off) = (front_spread(&stirred, w), front_spread(&still, w));
    eprintln!("loaded {loaded} kept {kept}; front spread on {e_on} off {e_off}");
    assert!(
        (kept - loaded).abs() < 1e-3 * loaded,
        "the swirl moves pigment, it does not make or lose it: {loaded} -> {kept}"
    );
    assert!(
        e_on > 3.0 * e_off.max(1.0),
        "stirring should finger the front: spread on {e_on} off {e_off} cells"
    );
}

/// A ragged standing film on a `size` grid stretched to `aspect`: random
/// depths (some too thin to swirl), dry holes and dry margins, wet cells on
/// every grid border, and a random suspended load in the wet cells.
fn ragged_film(seed: u64, size: u32, aspect: f32) -> SimulationGrid {
    let field = PaperField::generate(&Paper::cold_press(Seed(seed)), size, size);
    let mut grid = SimulationGrid::new(&field, 2)
        .with_aspect(aspect)
        .with_swirl_seed(Seed(seed));
    let mut rng = Seed(seed).stream();
    let w = size as usize;
    let n = w * w;
    for i in 0..n {
        let (x, y) = (i % w, i / w);
        let margin = (x > w * 5 / 8 && y > w * 5 / 8) || (x < w / 5 && y > w * 3 / 4);
        if margin || rng.next_f32() < 0.03 {
            continue;
        }
        grid.wet[i] = 1.0;
        grid.pressure[i] = 0.05 + 0.95 * rng.next_f32();
        for k in 0..2 {
            grid.pigments_in_water[k * n + i] = rng.next_f32();
        }
    }
    grid
}

/// This tick's tapered stream function at the cell corners, as
/// `sim::swirl_stream_tick` leaves it.
fn stream_function(grid: &SimulationGrid, params: &SimParams) -> Vec<f32> {
    let n = grid.cell_count();
    let geo = swirl::Geometry::new(
        grid.width,
        grid.aspect,
        params.swirl_speed,
        params.swirl_frequency,
    );
    let (mut across, mut distance) = (vec![0.0; n], vec![0.0; n]);
    let mut psi = vec![0.0; (grid.width as usize + 1) * (grid.height as usize + 1)];
    sim::pass_swirl_distance_h(grid, params, &geo, &mut across);
    sim::pass_swirl_distance_v(grid, &geo, &across, &mut distance);
    sim::pass_swirl_stream(grid, params, &geo, &distance, &mut psi);
    psi
}

/// One tick's pigment move alone (the swirl stream, the share limiter and
/// the advection gather), keeping the water it would have moved where it is,
/// so a test sees what the pigment step does to a film it chose. Returns the
/// water the gather would have left.
fn move_pigment(grid: &mut SimulationGrid, params: &SimParams) -> Vec<f32> {
    let n = grid.cell_count();
    let psi = if params.swirl_speed > 0.0 {
        stream_function(grid, params)
    } else {
        vec![0.0; (grid.width as usize + 1) * (grid.height as usize + 1)]
    };
    let mut share = vec![1.0; n];
    sim::pass_pigment_share(grid, params, &psi, &mut share);
    let blurred = grid.wet.clone();
    let mut g = vec![0.0; n * grid.pigment_count];
    let mut p = vec![0.0; n];
    sim::pass_advect(grid, params, &blurred, &psi, &share, &mut g, &mut p);
    grid.pigments_in_water = g;
    grid.tick += 17;
    p
}

/// Parameters under which only the swirl moves pigment: no pigment diffusion
/// (the ragged film's velocity is zero).
fn swirl_alone() -> SimParams {
    SimParams {
        pigment_diffusion: 0.0,
        ..SimParams::default()
    }
}

fn suspended(grid: &SimulationGrid, k: usize) -> f64 {
    let n = grid.cell_count();
    grid.pigments_in_water[k * n..(k + 1) * n]
        .iter()
        .map(|&v| v as f64)
        .sum()
}

#[test]
fn the_swirl_conserves_a_ragged_field_and_never_carries_pigment_into_a_blocked_cell() {
    let params = swirl_alone();
    // Square, both stretches, and a 12-cell grid smaller than one eddy.
    for (seed, size, aspect) in [(3, 96, 1.0), (11, 96, 0.25), (29, 96, 4.0), (5, 12, 1.0)] {
        let mut grid = ragged_film(seed, size, aspect);
        let before = grid.clone();
        for _ in 0..40 {
            move_pigment(&mut grid, &params);
        }
        for k in 0..2 {
            let (loaded, kept) = (suspended(&before, k), suspended(&grid, k));
            assert!(
                ((kept - loaded) / loaded).abs() < 1e-6,
                "seed {seed}: the swirl made or lost pigment {k}, {loaded} -> {kept}"
            );
        }
        let loaded = suspended(&before, 0) + suspended(&before, 1);
        let moved: f64 = grid
            .pigments_in_water
            .iter()
            .zip(&before.pigments_in_water)
            .map(|(a, b)| (a - b).abs() as f64)
            .sum();
        assert!(
            moved > 1e-2 * loaded,
            "seed {seed}: the swirl moved nothing ({moved})"
        );
        let n = grid.cell_count();
        for i in 0..n {
            for k in 0..2 {
                let now = grid.pigments_in_water[k * n + i];
                assert!(now >= 0.0, "seed {seed}: cell {i} went negative ({now})");
                if grid.wet[i] == 0.0 || grid.pressure[i] < params.swirl_depth {
                    assert_eq!(
                        now,
                        before.pigments_in_water[k * n + i],
                        "seed {seed}: blocked cell {i} gained or lost pigment"
                    );
                }
            }
        }
    }
}

#[test]
fn the_swirl_circulates_inside_the_film_and_no_face_leaves_it() {
    let params = SimParams::default();
    for (seed, size, aspect) in [(3, 96, 1.0), (11, 96, 0.25), (5, 12, 1.0)] {
        let mut grid = ragged_film(seed, size, aspect);
        grid.tick = 41;
        let psi = stream_function(&grid, &params);
        let w = size as usize;
        let (mut live, mut clamped) = (0, 0);
        for i in 0..w * w {
            let (x, y) = (i % w, i / w);
            let faces = sim::swirl_faces(&grid, &psi, i);
            let [l, r, u, d] = faces;
            if grid.wet[i] == 0.0 || grid.pressure[i] < params.swirl_depth {
                assert_eq!(faces, [0.0; 4], "blocked cell {i} swirls");
            }
            if x == 0 {
                assert_eq!(l, 0.0, "the swirl crosses the left border at {i}");
            }
            if y == 0 {
                assert_eq!(u, 0.0, "the swirl crosses the top border at {i}");
            }
            if x + 1 < w {
                assert_eq!(r, sim::swirl_faces(&grid, &psi, i + 1)[0], "right of {i}");
            } else {
                assert_eq!(r, 0.0, "the swirl crosses the right border at {i}");
            }
            if y + 1 < w {
                assert_eq!(d, sim::swirl_faces(&grid, &psi, i + w)[2], "below {i}");
            } else {
                assert_eq!(d, 0.0, "the swirl crosses the bottom border at {i}");
            }
            // What the swirl brings a cell it takes away again, wherever
            // the face clamp leaves the stream function's differences alone.
            if faces.iter().all(|f| f.abs() < swirl::SWIRL_FACE_LIMIT) {
                assert!((r - l + d - u).abs() < 1e-4, "cell {i} diverges");
                live += faces.iter().any(|&f| f != 0.0) as u32;
            } else {
                clamped += 1;
            }
        }
        assert!(live > 0, "seed {seed}: no face carries any swirl");
        eprintln!("seed {seed}: {live} cells swirl freely, {clamped} at the clamp");

        // A function of (corner, tick, seed) alone.
        assert_eq!(psi, stream_function(&grid, &params));
        grid.tick += 1;
        assert_ne!(
            psi,
            stream_function(&grid, &params),
            "the stream function must drift with the tick"
        );
    }
}

/// Every share a cell can give at once, each as large as it gets: the swirl
/// at its face clamp, pigment diffusion at its limit and the flow at the
/// velocity bound. Together they ask a cell for more than it holds, which
/// only the share limiter turns back into a redistribution.
#[test]
fn a_cell_asked_for_more_pigment_than_it_holds_gives_all_of_it_and_no_more() {
    let params = SimParams {
        swirl_speed: swirl::SWIRL_MAX_SPEED,
        pigment_diffusion: 1.0,
        ..SimParams::default()
    };
    for (seed, size, aspect) in [(3, 96, 1.0), (29, 96, 4.0)] {
        let mut grid = ragged_film(seed, size, aspect);
        let mut rng = Seed(seed ^ 0x55).stream();
        let n = grid.cell_count();
        let w = size as usize;
        for i in 0..n {
            // Flow only between wet cells, as `bound_velocity` leaves it.
            let wet = |j: usize| grid.wet[j] != 0.0;
            let (x, y) = (i % w, i / w);
            if !wet(i) {
                continue;
            }
            let u = (rng.next_f32() - 0.5) * 2.0 * params.max_velocity;
            let v = (rng.next_f32() - 0.5) * 2.0 * params.max_velocity;
            let u_open = if u > 0.0 {
                x + 1 < w && wet(i + 1)
            } else {
                x > 0 && wet(i - 1)
            };
            let v_open = if v > 0.0 {
                y + 1 < w && wet(i + w)
            } else {
                y > 0 && wet(i - w)
            };
            grid.velocity_u[i] = if u_open { u } else { 0.0 };
            grid.velocity_v[i] = if v_open { v } else { 0.0 };
        }
        let psi = stream_function(&grid, &params);
        let mut share = vec![1.0; n];
        sim::pass_pigment_share(&grid, &params, &psi, &mut share);
        let limited = share.iter().filter(|&&s| s < 1.0).count();
        assert!(
            limited > n / 20,
            "seed {seed}: only {limited} cells are over-asked; the test does not reach the limiter"
        );

        let before = grid.clone();
        for _ in 0..25 {
            move_pigment(&mut grid, &params);
        }
        for k in 0..2 {
            let (loaded, kept) = (suspended(&before, k), suspended(&grid, k));
            assert!(
                ((kept - loaded) / loaded).abs() < 1e-5,
                "seed {seed}: pigment {k} made or lost, {loaded} -> {kept}"
            );
        }
        for (i, &g) in grid.pigments_in_water.iter().enumerate() {
            assert!(g >= 0.0 && g.is_finite(), "seed {seed}: entry {i} is {g}");
            if grid.wet[i % n] == 0.0 {
                assert_eq!(g, before.pigments_in_water[i], "dry cell {} changed", i % n);
            }
        }
    }
}

#[test]
fn the_swirl_never_moves_water() {
    let on = SimParams::default();
    let off = SimParams {
        swirl_speed: 0.0,
        ..on
    };
    let grid = ragged_film(7, 96, 1.0);
    let stirred = move_pigment(&mut grid.clone(), &on);
    let still = move_pigment(&mut grid.clone(), &off);
    assert_eq!(
        stirred, still,
        "the swirl changed the water the gather left"
    );
}
