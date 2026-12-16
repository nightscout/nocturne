//! Renders a fixed panel of artworks for judging the finished look: a solid
//! shape, glazed overlaps, hero landscapes, a loose wash and small icons, each
//! over a light ground (subtractive) and a dark one (luminous), plus a few
//! mid-reveal frames:
//!
//! ```text
//! cargo run -p water-ui-infra --example look_panel --release -- <out_dir> [--reveal] [--only <name>]
//! ```
//!
//! Files land as `<out>/<name>_<light|dark>.png` at the size the artwork would
//! be shown at (48 and 128 px for the icon tiers, 512 on the long side for the
//! rest); `--reveal` adds `<name>_reveal_<nn>_<ground>.png` at 256 px.
//!
//! `WUI_SIM` and `WUI_RENDER` override `SimParams` / `RenderParams` fields for
//! one run without rebuilding, as comma-separated `field=value` pairs
//! (`WUI_SIM=flow_outward_eta=0.1,stain_bite=0.2`), so a tuning can be tried
//! before it becomes a default.

use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};

use water_ui_core::application::{Exporter, Playback, Renderer};
use water_ui_core::domain::optics::RenderParams;
use water_ui_core::domain::sim::SimParams;
use water_ui_core::domain::{Background, Image, Palette, Rgb, Scene, Seed};
use water_ui_infra::authoring::{
    ArtworkCatalogue, DEFAULT_INTENSITY, DetailLevel, IconHints, parse_icon_elements,
    svg_icon_scene,
};
use water_ui_infra::document::{parse_scene_json, scene_to_json};
use water_ui_infra::export::{PngExporter, srgb_to_linear};
use water_ui_infra::gpu::{GpuContext, GpuEngine};

const SEED: Seed = Seed(42);
const DURATION_MS: f32 = 4000.0;
const REVEAL_AT: [f32; 6] = [0.08, 0.2, 0.4, 0.6, 0.8, 0.95];

fn hex(rgb: u32) -> Rgb {
    Rgb::new(
        srgb_to_linear(((rgb >> 16) & 0xff) as f32 / 255.0),
        srgb_to_linear(((rgb >> 8) & 0xff) as f32 / 255.0),
        srgb_to_linear((rgb & 0xff) as f32 / 255.0),
    )
}

fn write_png(dir: &Path, name: &str, image: &Image) {
    let bytes = PngExporter.encode(image).expect("png encode");
    fs::write(dir.join(name), bytes).expect("write png");
}

macro_rules! override_fields {
    ($target:expr, $var:literal, [$($field:ident),* $(,)?]) => {
        if let Ok(spec) = std::env::var($var) {
            for pair in spec.split(',').filter(|p| !p.trim().is_empty()) {
                let (key, value) = pair.split_once('=').unwrap_or_else(|| panic!("{}: `{pair}` is not field=value", $var));
                let value: f32 = value.trim().parse().unwrap_or_else(|_| panic!("{}: `{pair}` value", $var));
                match key.trim() {
                    $(stringify!($field) => $target.$field = value,)*
                    other => panic!("{}: unknown field `{other}`", $var),
                }
            }
        }
    };
}

fn params() -> (SimParams, RenderParams) {
    let mut sim = SimParams::default();
    override_fields!(
        sim,
        "WUI_SIM",
        [
            slope_gain,
            pressure_gain,
            viscosity,
            drag,
            flow_outward_eta,
            pigment_diffusion,
            water_diffusion,
            diffusion_depth,
            deposition_rate,
            lift_rate,
            wet_lo,
            wet_hi,
            settle_base,
            dry_deposition,
            settle_curve,
            capillary_absorb,
            capillary_epsilon,
            capillary_sigma,
            capillary_rate,
            capillary_dry,
            wet_capillary_dry,
            capillary_seep,
            evaporation,
            mask_evaporation,
            wet_settle,
            stain_bite,
            carry,
            lift_still,
            lift_flow_gain,
            swirl_speed,
            swirl_frequency,
            swirl_drift,
            swirl_depth,
        ]
    );
    if let Ok(v) = std::env::var("WUI_BLUR") {
        sim.blur_radius = v.parse().expect("WUI_BLUR");
    }
    if let Ok(v) = std::env::var("WUI_JACOBI") {
        sim.jacobi_iterations = v.parse().expect("WUI_JACOBI");
    }
    let mut render = RenderParams::default();
    override_fields!(
        render,
        "WUI_RENDER",
        [
            granulation_gain,
            wet_pigment_visibility,
            thickness_scale,
            wet_darken,
            wet_sheen_add,
            sheen_depth,
            wet_scatter_loss,
            wet_absorb_gain,
            optical_gamma,
            optical_max,
            optical_mid,
            surface_k1,
            surface_k2,
            surface_coverage_gain,
            paper_tooth,
            paper_relief,
        ]
    );
    (sim, render)
}

struct Item {
    name: &'static str,
    /// Long side of the output in pixels.
    long: u32,
    build: Box<dyn Fn(Background) -> Scene>,
    reveal: bool,
}

fn catalogue(
    id: &'static str,
    palette: Palette,
    detail: DetailLevel,
) -> Box<dyn Fn(Background) -> Scene> {
    Box::new(move |background| {
        ArtworkCatalogue::by_id_for(id, SEED, &palette, DEFAULT_INTENSITY, detail, background)
            .expect("catalogue id")
    })
}

fn lucide(
    name: &'static str,
    palette: Palette,
    detail: DetailLevel,
) -> Box<dyn Fn(Background) -> Scene> {
    let json = fs::read_to_string(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/tests/fixtures/lucide-icons.json"
    ))
    .expect("tests/fixtures/lucide-icons.json");
    let data: BTreeMap<String, serde_json::Value> = serde_json::from_str(&json).expect("icon map");
    let elements = parse_icon_elements(&data[name].to_string()).expect("icon elements");
    Box::new(move |background| {
        svg_icon_scene(
            name,
            &elements,
            SEED,
            &palette,
            DEFAULT_INTENSITY,
            detail,
            background,
            None,
            &IconHints::default(),
        )
    })
}

fn legacy(name: &'static str, palette: Palette) -> Box<dyn Fn(Background) -> Scene> {
    Box::new(move |background| {
        let mut scene = ArtworkCatalogue::build(name, SEED, palette.clone()).expect("legacy entry");
        scene.background = background;
        scene
    })
}

/// The glucose bloom of `packages/water-ui/src/api/bloom-scene.ts`, level
/// trend, on a 2.4:1 canvas: three charges dabbed into a wetted sheet every
/// tick of their growth.
fn bloom() -> Box<dyn Fn(Background) -> Scene> {
    Box::new(move |background| {
        let donor = ArtworkCatalogue::by_id_for_with_resolution(
            "avatar-wash",
            SEED,
            &Palette::slate(),
            DEFAULT_INTENSITY,
            DetailLevel::Large,
            background,
            Some(256),
        )
        .expect("donor");
        let mut doc: serde_json::Value =
            serde_json::from_str(&scene_to_json(&donor).expect("donor json")).expect("json");
        let (width, height) = (480.0f32, 200.0f32);
        let mut events = Vec::new();
        for i in 0..4 {
            let y = (i as f32 + 0.5) / 4.0;
            events.push(serde_json::json!({"at_tick": 0, "op": {"water": {
                "path": [[0.02, y], [0.98, y]], "radius": [0.42, 0.42], "water": 0.9, "softness": 0.8}}}));
        }
        let ease = |t: f32| 1.0 - (1.0 - t).powf(2.2);
        for i in 0..3 {
            let (x, y) = ((i as f32 + 0.5) / 3.0, 0.5 + 0.01 * (i as f32 - 1.0));
            let (size, phase) = (0.9 + 0.1 * i as f32, 2.0 * i as f32);
            for step in 0..90 {
                let t = (step + 1) as f32 / 90.0;
                let r = ((0.07 + 0.88 * ease(t)) * size).min(1.0);
                let drift = r * 0.18;
                let cx = (x + (t * 3.0 + phase).sin() * drift * height / width).clamp(0.02, 0.98);
                let cy = (y + (t * 2.3 + phase).cos() * drift).clamp(0.02, 0.98);
                events.push(
                    serde_json::json!({"at_tick": 1 + i * 7 + step, "op": {"dab": {
                    "center": [cx, cy], "radius": r, "pigment": 0,
                    "concentration": 0.06 * (0.4 + DEFAULT_INTENSITY * 0.857),
                    "water": 0.5, "softness": 0.85}}}),
                );
            }
        }
        events.push(serde_json::json!({"at_tick": 132, "op": {"dry": {"rate": 3.0}}}));
        events.push(serde_json::json!({"at_tick": 132, "op": {"settle": {"share": 4.5 / 88.0}}}));
        events.push(serde_json::json!({"at_tick": 220, "op": "dry_all"}));
        // Body colour for sRGB (0.30, 0.69, 0.45): K = S (1 - R)^2 / (2 R).
        let reflect: Vec<f32> = [0.30f32, 0.69, 0.45]
            .iter()
            .map(|c| (srgb_to_linear(*c) * 1.5).clamp(0.002, 0.97))
            .collect();
        let k: Vec<f32> = reflect
            .iter()
            .map(|r| 5.0 * (1.0 - r).powi(2) / (2.0 * r))
            .collect();
        let name = doc["palette"]["name"].clone();
        doc["id"] = "bloom-slate-42".into();
        doc["size_hint"] = serde_json::json!([width as u32, height as u32]);
        doc["palette"] = serde_json::json!({"name": name, "entries": [{"role": "base_wash", "pigment": {
            "name": "body_colour", "k": k, "s": [5.0, 5.0, 5.0],
            "density": 0.7, "staining_power": 0.5, "granulation": 0.9}}]});
        doc["timeline"] = serde_json::json!({"total_ticks": 220, "events": events});
        parse_scene_json(&doc.to_string()).expect("bloom scene")
    })
}

fn panel() -> Vec<Item> {
    use DetailLevel::{Large, Medium, Small};
    let item = |name, long, build, reveal| Item {
        name,
        long,
        build,
        reveal,
    };
    vec![
        item(
            "heart_L",
            512,
            catalogue("heart", Palette::ember(), Large),
            true,
        ),
        item(
            "heart_M",
            128,
            catalogue("heart", Palette::ember(), Medium),
            false,
        ),
        item(
            "heart_S",
            48,
            catalogue("heart", Palette::ember(), Small),
            false,
        ),
        item("cpu_L", 512, lucide("cpu", Palette::slate(), Large), false),
        item("cpu_M", 128, lucide("cpu", Palette::slate(), Medium), false),
        item("cpu_S", 48, lucide("cpu", Palette::slate(), Small), false),
        item(
            "clock_M",
            128,
            catalogue("clock", Palette::slate(), Medium),
            false,
        ),
        item(
            "clock_S",
            48,
            catalogue("clock", Palette::slate(), Small),
            false,
        ),
        item(
            "shapes_L",
            512,
            catalogue("overlapping-shapes", Palette::dusk(), Large),
            true,
        ),
        item(
            "shapes_M",
            128,
            catalogue("overlapping-shapes", Palette::dusk(), Medium),
            false,
        ),
        item(
            "shore_L",
            512,
            catalogue("moonlit-shoreline", Palette::moonlight(), Large),
            true,
        ),
        item(
            "mountains_L",
            512,
            catalogue("distant-mountains", Palette::moonlight(), Large),
            false,
        ),
        item("wash_L", 512, legacy("wash", Palette::water()), true),
        item(
            "avatar_L",
            512,
            catalogue("avatar-wash", Palette::water(), Large),
            false,
        ),
        item("glaze_L", 512, legacy("glaze_pair", Palette::dusk()), false),
        item(
            "moon_L",
            512,
            legacy("crescent_moon", Palette::moonlight()),
            false,
        ),
        item("bloom_L", 480, bloom(), true),
        item(
            "cgm_L",
            512,
            catalogue("cgm-sensor", Palette::moonlight(), Large),
            false,
        ),
        item(
            "cgm_M",
            128,
            catalogue("cgm-sensor", Palette::moonlight(), Medium),
            false,
        ),
        item(
            "cgm_S",
            48,
            catalogue("cgm-sensor", Palette::moonlight(), Small),
            false,
        ),
        item(
            "rocket_L",
            512,
            lucide("rocket", Palette::ember(), Large),
            false,
        ),
        item(
            "rocket_M",
            128,
            lucide("rocket", Palette::ember(), Medium),
            false,
        ),
        item(
            "rocket_S",
            48,
            lucide("rocket", Palette::ember(), Small),
            false,
        ),
        item(
            "moss_L",
            512,
            catalogue("confirmation-mark", Palette::moss(), Large),
            false,
        ),
    ]
}

fn output_size(scene: &Scene, long: u32) -> (u32, u32) {
    let (w, h) = (scene.size_hint.width as f32, scene.size_hint.height as f32);
    if w >= h {
        (long, ((long as f32 * h / w).round() as u32).max(1))
    } else {
        (((long as f32 * w / h).round() as u32).max(1), long)
    }
}

/// The scenario of the core test
/// `standing_water_stirs_tendrils_without_moving_or_losing_pigment`, with the
/// overridden parameters: a film held wet for 240 ticks. Prints how much
/// pigment survives, which is all of it unless a cell reached a clamp.
fn standing_probe(params: &SimParams) {
    use water_ui_core::domain::sim::{self, PigmentCoefficients, Scratch};
    use water_ui_core::domain::{Operation, Paper, PaperField, SimulationGrid};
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
    let coef = PigmentCoefficients::from_palette(&palette);
    let mut scratch = Scratch::for_grid(&grid);
    let loaded = grid.total_pigment();
    for _ in 0..240 {
        sim::step(&mut grid, &coef, params, &mut scratch);
    }
    let peak = grid
        .pigments_in_water
        .iter()
        .chain(&grid.pigments_deposited)
        .cloned()
        .fold(0.0f32, f32::max);
    println!(
        "standing probe: loaded {loaded:.2} kept {:.2} ({:.4} lost), peak cell {peak:.2}",
        grid.total_pigment(),
        1.0 - grid.total_pigment() / loaded
    );
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    if std::env::var("WUI_PROBE").is_ok() {
        standing_probe(&params().0);
        return;
    }
    let reveal = args.iter().any(|a| a == "--reveal");
    let only = args
        .iter()
        .position(|a| a == "--only")
        .and_then(|i| args.get(i + 1))
        .cloned();
    let out_dir: PathBuf = args
        .iter()
        .find(|a| !a.starts_with("--") && Some(*a) != only.as_ref())
        .map(PathBuf::from)
        .expect("usage: look_panel <out_dir> [--reveal] [--only <name>]");
    fs::create_dir_all(&out_dir).expect("create out dir");

    let Some(ctx) = GpuContext::try_new().expect("gpu context") else {
        eprintln!("no GPU adapter available");
        std::process::exit(2);
    };
    let (sim, render) = params();
    let mut gpu = GpuEngine::with_params(ctx, sim, render).expect("gpu engine");
    let grounds = [
        ("light", hex(0xf7f5f0), Background::Transparent),
        ("dark", hex(0x0f1420), Background::TransparentOnDark),
    ];
    for item in panel() {
        if only.as_deref().is_some_and(|o| !item.name.starts_with(o)) {
            continue;
        }
        for (ground, colour, background) in grounds {
            let scene = (item.build)(background);
            scene.validate().expect("valid scene");
            let (w, h) = output_size(&scene, item.long);
            let mut pb = Playback::new(gpu, scene.clone(), DURATION_MS).expect("playback");
            if reveal && item.reveal {
                for (i, at) in REVEAL_AT.iter().enumerate() {
                    pb.seek_progress(*at).expect("seek");
                    let (rw, rh) = output_size(&scene, 256);
                    let frame = pb.simulator().render(rw, rh).expect("render");
                    write_png(
                        &out_dir,
                        &format!("{}_reveal_{i:02}_{ground}.png", item.name),
                        &frame.composite_over(colour),
                    );
                }
            }
            pb.finish_immediately().expect("finish");
            if std::env::var("WUI_STATS").is_ok() {
                let grid = pb.simulator().read_grid().expect("read grid");
                let n = grid.cell_count();
                let mut amounts: Vec<f32> = (0..n)
                    .map(|i| {
                        (0..grid.pigment_count)
                            .map(|k| grid.pigments_deposited[k * n + i])
                            .sum::<f32>()
                    })
                    .filter(|a| *a > 0.02)
                    .collect();
                // Mean deposit by distance (in cells, 4-connected) from bare paper.
                let (gw, gh) = (grid.width as usize, grid.height as usize);
                let total: Vec<f32> = (0..n)
                    .map(|i| {
                        (0..grid.pigment_count)
                            .map(|k| grid.pigments_deposited[k * n + i])
                            .sum::<f32>()
                    })
                    .collect();
                let mut dist = vec![0u32; n];
                let mut frontier: Vec<usize> = (0..n).filter(|&i| total[i] <= 0.02).collect();
                let mut seen: Vec<bool> = total.iter().map(|a| *a <= 0.02).collect();
                let mut d = 0;
                while !frontier.is_empty() && d < 12 {
                    d += 1;
                    let mut next = Vec::new();
                    for &i in &frontier {
                        let (x, y) = (i % gw, i / gw);
                        let mut visit = |j: usize| {
                            if !seen[j] {
                                seen[j] = true;
                                dist[j] = d;
                                next.push(j);
                            }
                        };
                        if x > 0 {
                            visit(i - 1);
                        }
                        if x + 1 < gw {
                            visit(i + 1);
                        }
                        if y > 0 {
                            visit(i - gw);
                        }
                        if y + 1 < gh {
                            visit(i + gw);
                        }
                    }
                    frontier = next;
                }
                let mut profile = String::new();
                for d in 1..=8u32 {
                    let cells: Vec<f32> =
                        (0..n).filter(|&i| dist[i] == d).map(|i| total[i]).collect();
                    if !cells.is_empty() {
                        profile.push_str(&format!(
                            " {:.2}",
                            cells.iter().sum::<f32>() / cells.len() as f32
                        ));
                    }
                }
                let inner: Vec<f32> = (0..n)
                    .filter(|&i| total[i] > 0.02 && (dist[i] == 0 || dist[i] > 8))
                    .map(|i| total[i])
                    .collect();
                println!(
                    "  mean deposit by cells from edge (1..8):{profile}; interior {:.2}",
                    inner.iter().sum::<f32>() / inner.len().max(1) as f32
                );
                amounts.sort_by(f32::total_cmp);
                let at = |q: f32| amounts[((amounts.len() - 1) as f32 * q) as usize];
                if !amounts.is_empty() {
                    println!(
                        "  deposit over {} painted cells: p10 {:.2} p50 {:.2} p90 {:.2} p98 {:.2} max {:.2}",
                        amounts.len(),
                        at(0.1),
                        at(0.5),
                        at(0.9),
                        at(0.98),
                        at(1.0)
                    );
                }
            }
            let image = pb.simulator().render(w, h).expect("render");
            write_png(
                &out_dir,
                &format!("{}_{ground}.png", item.name),
                &image.composite_over(colour),
            );
            println!(
                "{:<12} {ground:<5} sim {:>3}^2 {:>3} ticks -> {w}x{h}",
                item.name, scene.sim_resolution.0, scene.timeline.total_ticks
            );
            gpu = pb.into_simulator();
        }
    }
    println!("wrote PNGs to {}", out_dir.display());
}
