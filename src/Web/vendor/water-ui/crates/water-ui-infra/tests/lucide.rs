//! The Lucide test-set contract: every icon in `tests/fixtures/lucide-icons.json`
//! builds a valid ink-and-wash scene for every detail level and both grounds,
//! with the per-icon hints the web library ships applied.

use water_ui_core::domain::PigmentRole;
use water_ui_core::domain::{Background, Operation, Palette, Seed};
use water_ui_infra::authoring::{
    DetailLevel, FLATTEN_TOLERANCE, IconHints, parse_icon_elements, parse_icon_hints,
    svg_icon_scene,
};

const ICON_JSON: &str = concat!(
    env!("CARGO_MANIFEST_DIR"),
    "/tests/fixtures/lucide-icons.json"
);

const TEST_SET: [&str; 18] = [
    "clock",
    "calendar",
    "heart",
    "key",
    "phone",
    "bell",
    "database",
    "fingerprint",
    "server",
    "syringe",
    "sprout",
    "scale",
    "battery",
    "flag",
    "book-open",
    "megaphone",
    "rocket",
    "cpu",
];

/// The library's built-in tuning (`src/api/icon-hints.ts`), mirrored so the
/// Rust side exercises the same hints the browser ships.
const TEST_HINTS_JSON: &str = r#"{
  "key": { "holes": [[7.5, 15.5, 2.2]] }
}"#;

fn hints(name: &str) -> IconHints {
    let table: serde_json::Map<String, serde_json::Value> =
        serde_json::from_str(TEST_HINTS_JSON).expect("hints table");
    table
        .get(name)
        .map(|v| parse_icon_hints(&v.to_string()).expect("hints parse"))
        .unwrap_or_default()
}

fn elements(name: &str) -> Vec<water_ui_infra::authoring::IconNode> {
    let json = std::fs::read_to_string(ICON_JSON).expect("tests/fixtures/lucide-icons.json");
    let data: serde_json::Map<String, serde_json::Value> =
        serde_json::from_str(&json).expect("icon map");
    let list = data
        .get(name)
        .unwrap_or_else(|| panic!("{name} missing from icon map"))
        .to_string();
    parse_icon_elements(&list).unwrap_or_else(|e| panic!("{name}: {e}"))
}

#[test]
fn every_icon_builds_a_valid_scene_for_every_detail_and_ground() {
    let palette = Palette::moonlight();
    for &name in &TEST_SET {
        let elements = elements(name);
        let hints = hints(name);
        for detail in DetailLevel::ALL {
            for background in [Background::Transparent, Background::TransparentOnDark] {
                let scene = svg_icon_scene(
                    name,
                    &elements,
                    Seed(7),
                    &palette,
                    0.7,
                    detail,
                    background,
                    None,
                    &hints,
                );
                assert_eq!(
                    scene.validate(),
                    Ok(()),
                    "{name} / {detail:?} / {background:?}"
                );
                assert_eq!(scene.background, background, "{name}");
                assert!(
                    scene.id.0.starts_with(&format!("lucide-{name}-")),
                    "{name} id: {}",
                    scene.id.0
                );
                assert_eq!(scene.sim_resolution.0, detail.sim_resolution(), "{name}");
            }
        }
    }
}

#[test]
fn small_is_simpler_than_large() {
    let palette = Palette::dusk();
    for &name in &TEST_SET {
        let elements = elements(name);
        let hints = hints(name);
        let small = svg_icon_scene(
            name,
            &elements,
            Seed(3),
            &palette,
            0.7,
            DetailLevel::Small,
            Background::Transparent,
            None,
            &hints,
        );
        let large = svg_icon_scene(
            name,
            &elements,
            Seed(3),
            &palette,
            0.7,
            DetailLevel::Large,
            Background::Transparent,
            None,
            &hints,
        );
        assert!(
            small.timeline.events.len() <= large.timeline.events.len(),
            "{name}: small {} events vs large {}",
            small.timeline.events.len(),
            large.timeline.events.len()
        );
        assert!(
            small.timeline.total_ticks < large.timeline.total_ticks,
            "{name}"
        );
    }
}

#[test]
fn same_inputs_build_identical_scenes() {
    let palette = Palette::moss();
    for &name in &TEST_SET {
        let elements = elements(name);
        let hints = hints(name);
        let a = svg_icon_scene(
            name,
            &elements,
            Seed(11),
            &palette,
            0.7,
            DetailLevel::Medium,
            Background::Transparent,
            None,
            &hints,
        );
        let b = svg_icon_scene(
            name,
            &elements,
            Seed(11),
            &palette,
            0.7,
            DetailLevel::Medium,
            Background::Transparent,
            None,
            &hints,
        );
        assert_eq!(a, b, "{name}");
    }
}

/// The shipped table is exactly the one mirrored above, so the Rust side
/// exercises the hints the browser sends.
#[test]
fn the_mirrored_hints_match_the_shipped_table() {
    let shipped = std::fs::read_to_string(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/../../packages/water-ui/scripts/icon-hints.json"
    ))
    .expect("packages/water-ui/scripts/icon-hints.json");
    let shipped: serde_json::Value = serde_json::from_str(&shipped).expect("shipped hints");
    let mirrored: serde_json::Value = serde_json::from_str(TEST_HINTS_JSON).expect("hints table");
    assert_eq!(shipped, mirrored);
    for (name, entry) in shipped.as_object().expect("a table keyed by icon name") {
        parse_icon_hints(&entry.to_string()).unwrap_or_else(|e| panic!("{name}: {e}"));
    }
}

/// Ink and wash: at every detail level each Lucide subpath, closed or open,
/// is drawn as one line in the mark role, the lines are set, and one wash is
/// flooded over them; nothing but the wash (and an enclosed detail's tint) is
/// stencilled.
#[test]
fn every_subpath_is_a_line_set_under_one_wash_at_every_detail() {
    let palette = Palette::slate();
    let shadow = palette.index_of(PigmentRole::Shadow).unwrap();
    let wash = palette.index_of(PigmentRole::BaseWash).unwrap();
    for &name in &TEST_SET {
        let elements = elements(name);
        let subpaths: usize = elements
            .iter()
            .map(|e| e.flatten(FLATTEN_TOLERANCE).len())
            .sum();
        for detail in DetailLevel::ALL {
            let scene = svg_icon_scene(
                name,
                &elements,
                Seed(5),
                &palette,
                0.7,
                detail,
                Background::Transparent,
                None,
                &hints(name),
            );
            let events = &scene.timeline.events;
            // The choreography cuts a stroke into spans; each stroke has
            // exactly one span starting at 0. A pool (the swell where the
            // brush dwells) narrows to a point; a line keeps its width.
            let starts = |pigment: usize, pools: bool| -> Vec<u32> {
                events
                    .iter()
                    .filter_map(|e| match &e.op {
                        Operation::Brush(s)
                            if s.pigment == pigment
                                && s.span.start == 0.0
                                && (pools
                                    || s.radius.start.min(s.radius.end) > s.radius.max() * 0.5) =>
                        {
                            Some(e.at_tick)
                        }
                        _ => None,
                    })
                    .collect()
            };
            let lines = starts(shadow, false);
            assert_eq!(lines.len(), subpaths, "{name} / {detail:?}: lines");
            let ink = starts(shadow, true);
            if detail == DetailLevel::Small {
                assert_eq!(ink.len(), subpaths, "{name}: no pools at Small");
            }
            let washes = starts(wash, true);
            assert_eq!(washes.len(), 1, "{name} / {detail:?}: one wash");
            let last_ink = *ink.iter().max().unwrap();
            let set = events
                .iter()
                .filter(|e| matches!(e.op, Operation::DryAll))
                .map(|e| e.at_tick)
                .find(|&t| t >= last_ink)
                .expect("the lines are set");
            assert!(
                last_ink <= set && set <= washes[0],
                "{name} / {detail:?}: last ink {last_ink}, set {set}, wash {}",
                washes[0]
            );
            let masks = events
                .iter()
                .filter(|e| matches!(&e.op, Operation::SetMask(_)))
                .count();
            let expected = if name == "cpu" { 2 } else { 1 };
            assert_eq!(masks, expected, "{name} / {detail:?}: stencils");
        }
    }
}

#[test]
fn fill_tints_exactly_the_named_subpaths() {
    let palette = Palette::moonlight();
    for (name, fill, stencils) in [
        // database: ellipse (closed) + cylinder sides (open) + mid ring (open).
        ("database", vec![1usize], 2usize),
        // flag: pole + pennant drawn as one open path.
        ("flag", vec![0usize], 2usize),
        // sprout: right leaf loop (open) + left leaf (closed) + ground line (open).
        ("sprout", vec![0usize], 2usize),
    ] {
        let elements = elements(name);
        let plain = svg_icon_scene(
            name,
            &elements,
            Seed(7),
            &palette,
            0.7,
            DetailLevel::Large,
            Background::Transparent,
            None,
            &IconHints::default(),
        );
        let hinted = svg_icon_scene(
            name,
            &elements,
            Seed(7),
            &palette,
            0.7,
            DetailLevel::Large,
            Background::Transparent,
            None,
            &IconHints {
                fill: fill.clone(),
                ..Default::default()
            },
        );
        let set_masks = |s: &water_ui_core::domain::Scene| {
            s.timeline
                .events
                .iter()
                .filter(|e| matches!(&e.op, Operation::SetMask(_)))
                .count()
        };
        // The untuned scene stencils only its underwash: a closed subpath is
        // an outline, not a body.
        assert_eq!(set_masks(&plain), 1, "{name}: the wash only");
        assert_eq!(set_masks(&hinted), stencils, "{name} stencils");
        assert_eq!(
            set_masks(&hinted),
            set_masks(&plain) + fill.len(),
            "{name}: each named subpath takes a tint"
        );
    }
}

/// The share of its ticks at which the sheet last held water (the measure
/// `reveal_preserves_the_artwork.rs` gates the catalogue's tails with).
fn wet_until(scene: water_ui_core::domain::Scene) -> f32 {
    use water_ui_core::application::{CpuEngine, Playback};
    let total = scene.timeline.total_ticks;
    let mut pb = Playback::new(CpuEngine::default(), scene, 1000.0)
        .unwrap()
        .with_tick_budget(0);
    let step = (total / 40).max(1);
    let (mut last_wet, mut tick) = (0u32, 0u32);
    while tick < total {
        let advance = step.min(total - tick);
        pb.advance_ticks(advance).unwrap();
        tick += advance;
        let grid = pb.simulator().grid().expect("cpu grid");
        if grid.wet.iter().any(|&w| w > 0.0) {
            last_wet = tick;
        }
    }
    last_wet as f32 / total.max(1) as f32
}

/// The two paint orders make the same marks but not the same reveal, which is
/// why ink first is the default. Wash first has to dry its wash before the
/// lines, so only the thin lines are left to settle and the sheet is dry soon
/// after the last of them; ink first leaves the wash wet over the set lines,
/// and it settles to the end of the timeline the way a catalogue icon's body
/// does (the catalogue's gate is 0.70 of the ticks). Run with `--nocapture`
/// for the shares.
#[test]
fn ink_first_keeps_the_sheet_settling_to_the_end() {
    let palette = Palette::moonlight();
    for name in ["database", "cpu"] {
        let scene = |ink_first: bool| {
            svg_icon_scene(
                name,
                &elements(name),
                Seed(11),
                &palette,
                0.7,
                DetailLevel::Medium,
                Background::Transparent,
                None,
                &IconHints {
                    ink_first,
                    ..hints(name)
                },
            )
        };
        let (wash_first, ink_first) = (wet_until(scene(false)), wet_until(scene(true)));
        println!("{name:<10} wet until {wash_first:.2} wash first, {ink_first:.2} ink first");
        assert!(
            ink_first >= 0.70,
            "{name}: ink first is dry at {ink_first:.2} of its ticks"
        );
        assert!(
            ink_first > wash_first,
            "{name}: ink first ({ink_first:.2}) should outlast wash first ({wash_first:.2})"
        );
    }
}
