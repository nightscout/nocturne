//! Lucide icons as watercolour scenes, painted as ink and wash.
//!
//! A Lucide element list is flattened into subpaths in the mapped design
//! space. Lucide icons are stroke-only and carry no fill semantics, so nothing
//! here guesses which shapes are solid. Instead the icon is painted the way an
//! illustrator does line-and-wash: one loose, pale, wet underwash behind the
//! icon's silhouette and every Lucide stroke - closed or open alike - drawn as
//! a brush line along its own path at about the Lucide stroke width, swelling
//! and darkening where the brush lands, lifts and turns. The lines are laid
//! and set first and the wash flooded over them, so it is still settling when
//! the reveal ends (`IconHints::ink_first`). A closed subpath is an outline,
//! not a fill.
//! The one exception is derivable without guessing: a small closed shape fully
//! enclosed by a larger one (a chip's core, a porthole) takes a second tint.

use std::f32::consts::TAU;

use serde::{Deserialize, Serialize};
use water_ui_core::domain::seed::SeedStream;
use water_ui_core::domain::{Background, Palette, Paper, PigmentRole, Point, Scene, Seed};

use super::geometry::Frame;
use super::{
    DetailLevel, Painting, SQUARE, Shape, Style, choreograph_scene, lift, role, stencil_body,
    style_for, tapered,
};

/// Default multiplier on the Lucide stroke half-width for the ink lines.
pub const MARK_RADIUS_FACTOR: f32 = 1.0;

/// Flatness bound for curve flattening, in 24-grid units.
pub const FLATTEN_TOLERANCE: f32 = 0.25;

/// The Lucide stroke is 2 units on a 24 grid, so its half-width in the mapped
/// frame (`0.1..0.9`) is `0.8 / 24`. A brush line is not one width: the body
/// of a stroke, where the brush is travelling, is laid at this share of it.
const LINE_RADIUS_SHARE: f32 = 0.66;
/// Where the brush lands, lifts, turns or is pressed again it spreads to this
/// share of the Lucide half-width and narrows away from there.
const POOL_RADIUS_SHARE: f32 = 0.94;
/// The one stroke a line is at `Small`, where the stamp is only a few cells
/// wide and a pool would be a cell or two.
const SMALL_LINE_RADIUS_SHARE: f32 = 0.66;
/// A subpath shorter than this (mapped scene units) is a dot (`h.01`), laid a
/// little fatter than a line so it survives as a mark.
const DOT_LENGTH: f32 = 0.01;
/// How far the fallback underwash sits inside the icon's convex hull before
/// its wobble: a loose wash misses the lines rather than tracing them.
const WASH_INSET: f32 = 0.9;
/// Cells along each side of the grid the underwash's silhouette is worked out
/// on. Coarse on purpose: the outline is smoothed and wobbled afterwards.
const WASH_GRID: usize = 56;
/// Cells within this of a stroke (mapped scene units) belong to the
/// silhouette before it is closed up and pulled back in.
const WASH_REACH: f32 = 0.05;
/// Gaps between strokes narrower than twice this are washed across.
const WASH_CLOSE: f32 = 0.055;
/// How far inside the strokes' centre lines the silhouette is pulled back.
/// More than a cell, so a lone line leaves nothing behind, not even a spine.
const WASH_PULL: f32 = 0.02;
/// How far the outline wanders either side of the silhouette.
const WASH_WOBBLE: f32 = 0.026;
/// The underwash never shrinks below this radius (mapped scene units), so an
/// icon that is a single line still gets a pool of colour behind it.
const WASH_MIN_RADIUS: f32 = 0.11;
/// An enclosed closed subpath is tinted only when it is at most this share of
/// the shape that encloses it; a larger one is a double outline, not a detail.
const TINT_MAX_AREA_SHARE: f32 = 0.5;
/// How far the underwash may bleed past its outline (mapped scene units).
const WASH_FEATHER: f32 = 0.014;
/// Paint amounts, designed at intensity 0.7 like the catalogue's.
const WASH_CONCENTRATION: f32 = 0.26;
const TINT_CONCENTRATION: f32 = 0.3;
/// The body of a line is a translucent glaze, not ink: the wash and the
/// paper show through it.
const LINE_CONCENTRATION: f32 = 0.3;
/// What a pool adds over the body where the brush dwelt.
const POOL_CONCENTRATION: f32 = 0.3;
/// A line at `Small` is one stroke with no pools, so it carries the tone of
/// body and pool together to stay legible at 48 px.
const SMALL_LINE_CONCENTRATION: f32 = 0.56;
/// How far a pool runs along the line before it has narrowed to nothing
/// (mapped scene units), and half the window a turn is measured over.
const POOL_LENGTH: f32 = 0.15;
const TURN_WINDOW: f32 = 0.04;
/// The share of its width a pool has narrowed to where it ends.
const POOL_TIP: f32 = 0.12;
/// The least change of direction across the window that counts as a turn.
const TURN_ANGLE: f32 = 0.9;
/// A run with no landing, lift or turn longer than this gets the brush
/// pressed down once more along it.
const RELOAD_RUN: f32 = 0.5;
const LINE_WATER: f32 = 0.3;
const LINE_SOFTNESS: f32 = 0.45;

/// Per-icon tuning over the ink-and-wash mapping. Travels with the icon
/// request, so it needs no rebuild to change.
#[derive(Debug, Clone, PartialEq)]
pub struct IconHints {
    /// Indices of subpaths (in flattened order: element order, then subpath
    /// order within a path) to tint: each is closed if open and takes a
    /// stencilled second tint in `tint_role` under its ink line. Explicit, so
    /// nothing is filled by guesswork.
    pub fill: Vec<usize>,
    /// Multiplier on the Lucide stroke half-width for the ink lines. 1.0 is
    /// the tuned default, which dries to about the Lucide weight.
    pub mark_radius: f32,
    /// Lines kept at `DetailLevel::Small` (longest first). The default keeps
    /// every line; an icon whose strokes crowd at 48 px can cap them.
    pub small_marks: usize,
    /// Circles lifted out of the wet underwash before it dries, in 24-grid
    /// units: `(cx, cy, r)`. For a key's hole and the like.
    pub holes: Vec<(f32, f32, f32)>,
    /// Pigment role of the underwash.
    pub body_role: PigmentRole,
    /// Pigment role of the ink lines.
    pub mark_role: PigmentRole,
    /// Pigment role of the second tint (enclosed shapes and `fill`).
    pub tint_role: PigmentRole,
    /// Whether the loose underwash is laid at all.
    pub wash: bool,
    /// Multiplier on the underwash's size about the icon's centre.
    pub wash_scale: f32,
    /// Whether small closed shapes enclosed by a larger one are tinted
    /// automatically. `fill` still tints the subpaths it names.
    pub tint: bool,
    /// Lay the lines first and flood the wash over them once they are set
    /// (the default), rather than wash first. The finished picture is much
    /// the same; the reveal differs: ink first, the icon is legible from the
    /// start and the wash stays wet to the end of the timeline; wash first,
    /// the wash has to be dried before the lines and the sheet is dry soon
    /// after the last of them.
    pub ink_first: bool,
}

impl Default for IconHints {
    fn default() -> Self {
        IconHints {
            fill: Vec::new(),
            mark_radius: MARK_RADIUS_FACTOR,
            small_marks: usize::MAX,
            holes: Vec::new(),
            body_role: PigmentRole::BaseWash,
            mark_role: PigmentRole::Shadow,
            tint_role: PigmentRole::Accent,
            wash: true,
            wash_scale: 1.0,
            tint: true,
            ink_first: true,
        }
    }
}

/// Serde mirror of [`IconHints`] for the icon request JSON. camelCase so the
/// TypeScript `IconHints` object serialises straight onto the wire; every
/// field is optional and an absent one keeps the default.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct IconHintsDoc {
    #[serde(default)]
    pub fill: Vec<usize>,
    #[serde(default)]
    pub mark_radius: Option<f32>,
    #[serde(default)]
    pub small_marks: Option<usize>,
    #[serde(default)]
    pub holes: Vec<[f32; 3]>,
    #[serde(default)]
    pub body_role: Option<String>,
    #[serde(default)]
    pub mark_role: Option<String>,
    #[serde(default)]
    pub tint_role: Option<String>,
    #[serde(default)]
    pub wash: Option<bool>,
    #[serde(default)]
    pub wash_scale: Option<f32>,
    #[serde(default)]
    pub tint: Option<bool>,
    #[serde(default)]
    pub ink_first: Option<bool>,
}

/// Parses the per-icon hints JSON; `""` or `{}` yields the default tuning.
pub fn parse_icon_hints(json: &str) -> Result<IconHints, IconParseError> {
    if json.trim().is_empty() {
        return Ok(IconHints::default());
    }
    let doc: IconHintsDoc =
        serde_json::from_str(json).map_err(|e| IconParseError::Json(e.to_string()))?;
    let defaults = IconHints::default();
    let holes = doc
        .holes
        .into_iter()
        .map(|[cx, cy, r]| (cx, cy, r))
        .collect();
    let role_or = |name: Option<String>, default: PigmentRole| match name {
        Some(role) => parse_hint_role(&role),
        None => Ok(default),
    };
    Ok(IconHints {
        fill: doc.fill,
        mark_radius: doc.mark_radius.unwrap_or(defaults.mark_radius),
        small_marks: doc.small_marks.unwrap_or(defaults.small_marks),
        holes,
        body_role: role_or(doc.body_role, defaults.body_role)?,
        mark_role: role_or(doc.mark_role, defaults.mark_role)?,
        tint_role: role_or(doc.tint_role, defaults.tint_role)?,
        wash: doc.wash.unwrap_or(defaults.wash),
        wash_scale: doc.wash_scale.unwrap_or(defaults.wash_scale),
        tint: doc.tint.unwrap_or(defaults.tint),
        ink_first: doc.ink_first.unwrap_or(defaults.ink_first),
    })
}

fn parse_hint_role(name: &str) -> Result<PigmentRole, IconParseError> {
    Ok(match name {
        "base_wash" => PigmentRole::BaseWash,
        "shadow" => PigmentRole::Shadow,
        "accent" => PigmentRole::Accent,
        "glow" => PigmentRole::Glow,
        other => return Err(IconParseError::Role(other.to_string())),
    })
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum IconParseError {
    Json(String),
    UnknownElement(String),
    MissingAttribute(String),
    Number(String, String),
    Path(String),
    Role(String),
}

impl std::fmt::Display for IconParseError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            IconParseError::Json(e) => write!(f, "icon list is not JSON: {e}"),
            IconParseError::UnknownElement(kind) => write!(f, "unknown element kind {kind:?}"),
            IconParseError::MissingAttribute(a) => write!(f, "element missing attribute {a}"),
            IconParseError::Number(a, e) => write!(f, "attribute {a} is not a number: {e}"),
            IconParseError::Path(e) => write!(f, "bad path data: {e}"),
            IconParseError::Role(role) => write!(f, "unknown pigment role {role:?}"),
        }
    }
}

impl std::error::Error for IconParseError {}

/// One element of the Lucide list, as `["circle", {"cx": "12", ...}]`.
#[derive(Debug, Clone, PartialEq)]
pub enum IconNode {
    Path {
        d: String,
    },
    Circle {
        cx: f32,
        cy: f32,
        r: f32,
    },
    Rect {
        x: f32,
        y: f32,
        width: f32,
        height: f32,
        rx: f32,
        ry: f32,
    },
    Line {
        x1: f32,
        y1: f32,
        x2: f32,
        y2: f32,
    },
    Ellipse {
        cx: f32,
        cy: f32,
        rx: f32,
        ry: f32,
    },
    Polyline(Vec<(f32, f32)>),
    Polygon(Vec<(f32, f32)>),
}

/// A flattened polyline in the 24-grid space, tagged by whether it closes.
#[derive(Debug, Clone, PartialEq)]
pub struct SubPath {
    pub points: Vec<(f32, f32)>,
    pub closed: bool,
}

impl SubPath {
    /// Arc length in the current space, for the `Small` gating.
    pub fn length(&self) -> f32 {
        self.points.windows(2).map(|w| len(w[0], w[1])).sum()
    }
}

/// Parses the Lucide element list (the JSON array form shipped in the icon
/// `.svelte` files).
pub fn parse_icon_elements(json: &str) -> Result<Vec<IconNode>, IconParseError> {
    let list: Vec<(String, serde_json::Map<String, serde_json::Value>)> =
        serde_json::from_str(json).map_err(|e| IconParseError::Json(e.to_string()))?;
    list.into_iter().map(icon_node).collect()
}

impl IconNode {
    /// Flattens the element to subpaths in the 24-grid space; `tolerance` is
    /// the flatness bound for curves, in grid units.
    pub fn flatten(&self, tolerance: f32) -> Vec<SubPath> {
        match self {
            IconNode::Path { d } => flatten_path(d, tolerance),
            IconNode::Circle { cx, cy, r } => vec![SubPath {
                points: circle(*cx, *cy, *r, 48),
                closed: true,
            }],
            IconNode::Ellipse { cx, cy, rx, ry } => vec![SubPath {
                points: ellipse(*cx, *cy, *rx, *ry, 48),
                closed: true,
            }],
            IconNode::Rect {
                x,
                y,
                width,
                height,
                rx,
                ry,
            } => vec![SubPath {
                points: rect(*x, *y, *width, *height, *rx, *ry),
                closed: true,
            }],
            IconNode::Line { x1, y1, x2, y2 } => vec![SubPath {
                points: vec![(*x1, *y1), (*x2, *y2)],
                closed: false,
            }],
            IconNode::Polyline(points) => vec![SubPath {
                points: points.clone(),
                closed: false,
            }],
            IconNode::Polygon(points) => {
                if points.is_empty() {
                    return vec![];
                }
                let mut pts = points.clone();
                pts.push(pts[0]);
                vec![SubPath {
                    points: pts,
                    closed: true,
                }]
            }
        }
    }
}

fn icon_node(
    (kind, attrs): (String, serde_json::Map<String, serde_json::Value>),
) -> Result<IconNode, IconParseError> {
    match kind.as_str() {
        "path" => Ok(IconNode::Path {
            d: attr(&attrs, "d")
                .ok_or(IconParseError::MissingAttribute("d".to_string()))?
                .to_string(),
        }),
        "circle" => Ok(IconNode::Circle {
            cx: attr_f32(&attrs, "cx")?,
            cy: attr_f32(&attrs, "cy")?,
            r: attr_f32(&attrs, "r")?,
        }),
        "rect" => {
            let rx = attr_f32(&attrs, "rx").unwrap_or(0.0);
            let ry = match attr(&attrs, "ry") {
                Some(_) => attr_f32(&attrs, "ry")?,
                None => rx,
            };
            Ok(IconNode::Rect {
                x: attr_f32(&attrs, "x").unwrap_or(0.0),
                y: attr_f32(&attrs, "y").unwrap_or(0.0),
                width: attr_f32(&attrs, "width")?,
                height: attr_f32(&attrs, "height")?,
                rx,
                ry,
            })
        }
        "line" => Ok(IconNode::Line {
            x1: attr_f32(&attrs, "x1")?,
            y1: attr_f32(&attrs, "y1")?,
            x2: attr_f32(&attrs, "x2")?,
            y2: attr_f32(&attrs, "y2")?,
        }),
        "ellipse" => Ok(IconNode::Ellipse {
            cx: attr_f32(&attrs, "cx")?,
            cy: attr_f32(&attrs, "cy")?,
            rx: attr_f32(&attrs, "rx")?,
            ry: attr_f32(&attrs, "ry")?,
        }),
        "polyline" | "polygon" => {
            let s = attr(&attrs, "points")
                .ok_or(IconParseError::MissingAttribute("points".to_string()))?;
            let points = parse_points(s)?;
            if kind == "polyline" {
                Ok(IconNode::Polyline(points))
            } else {
                Ok(IconNode::Polygon(points))
            }
        }
        other => Err(IconParseError::UnknownElement(other.to_string())),
    }
}

fn attr<'a>(attrs: &'a serde_json::Map<String, serde_json::Value>, key: &str) -> Option<&'a str> {
    attrs.get(key).and_then(|v| v.as_str())
}

fn attr_f32(
    attrs: &serde_json::Map<String, serde_json::Value>,
    key: &str,
) -> Result<f32, IconParseError> {
    let s = attr(attrs, key).ok_or_else(|| IconParseError::MissingAttribute(key.to_string()))?;
    s.parse::<f32>()
        .map_err(|e| IconParseError::Number(key.to_string(), e.to_string()))
}

fn parse_points(s: &str) -> Result<Vec<(f32, f32)>, IconParseError> {
    let nums = parse_numbers(s).map_err(IconParseError::Path)?;
    if nums.len() % 2 != 0 {
        return Err(IconParseError::Path(format!(
            "odd number of coordinates in {s:?}"
        )));
    }
    Ok(nums
        .as_chunks::<2>()
        .0
        .iter()
        .map(|&[x, y]| (x, y))
        .collect())
}

fn circle(cx: f32, cy: f32, r: f32, n: usize) -> Vec<(f32, f32)> {
    (0..n)
        .map(|i| {
            let a = i as f32 / n as f32 * TAU;
            (cx + r * a.cos(), cy + r * a.sin())
        })
        .collect()
}

fn ellipse(cx: f32, cy: f32, rx: f32, ry: f32, n: usize) -> Vec<(f32, f32)> {
    (0..n)
        .map(|i| {
            let a = i as f32 / n as f32 * TAU;
            (cx + rx * a.cos(), cy + ry * a.sin())
        })
        .collect()
}

fn rect(x: f32, y: f32, width: f32, height: f32, rx: f32, ry: f32) -> Vec<(f32, f32)> {
    let (x1, y1) = (x + width, y + height);
    let (rx, ry) = (rx.min(width * 0.5).max(0.0), ry.min(height * 0.5).max(0.0));
    if rx <= 0.0 || ry <= 0.0 {
        return vec![(x, y), (x1, y), (x1, y1), (x, y1)];
    }
    // The perimeter clockwise from the top-left corner, corners as little arcs.
    let corner = |cx: f32, cy: f32, from: f32, n: usize| {
        (0..=n)
            .map(|i| {
                let a = from + i as f32 / n as f32 * std::f32::consts::FRAC_PI_2;
                (cx + rx * a.cos(), cy + ry * a.sin())
            })
            .collect::<Vec<(f32, f32)>>()
    };
    let half_pi = std::f32::consts::FRAC_PI_2;
    let mut pts = Vec::with_capacity(4 * (3 + 1));
    pts.extend(corner(x1 - rx, y + ry, -half_pi, 3));
    pts.extend(corner(x1 - rx, y1 - ry, 0.0, 3));
    pts.extend(corner(x + rx, y1 - ry, half_pi, 3));
    pts.extend(corner(x + rx, y + ry, std::f32::consts::PI, 3));
    pts
}

// --- path parsing ---

fn parse_numbers(d: &str) -> Result<Vec<f32>, String> {
    let b = d.as_bytes();
    let mut out = Vec::new();
    let mut i = 0;
    while i < b.len() {
        if b[i].is_ascii_whitespace() || b[i] == b',' {
            i += 1;
            continue;
        }
        let start = i;
        if b[i] == b'+' || b[i] == b'-' {
            i += 1;
        }
        let mut digits = false;
        while i < b.len() && b[i].is_ascii_digit() {
            digits = true;
            i += 1;
        }
        if i < b.len() && b[i] == b'.' {
            i += 1;
            while i < b.len() && b[i].is_ascii_digit() {
                digits = true;
                i += 1;
            }
        }
        if digits && i < b.len() && (b[i] == b'e' || b[i] == b'E') {
            i += 1;
            if i < b.len() && (b[i] == b'+' || b[i] == b'-') {
                i += 1;
            }
            while i < b.len() && b[i].is_ascii_digit() {
                i += 1;
            }
        }
        if !digits {
            return Err(format!("malformed number at offset {start} in {d:?}"));
        }
        out.push(d[start..i].parse::<f32>().map_err(|e| e.to_string())?);
    }
    Ok(out)
}

fn flush_num(buf: &mut String, nums: &mut Vec<f32>) -> Result<(), IconParseError> {
    if !buf.is_empty() {
        nums.push(
            buf.parse::<f32>()
                .map_err(|e| IconParseError::Path(e.to_string()))?,
        );
        buf.clear();
    }
    Ok(())
}

fn tokenize(d: &str) -> Result<Vec<(char, Vec<f32>)>, IconParseError> {
    let mut out: Vec<(char, Vec<f32>)> = Vec::new();
    let mut cmd: Option<char> = None;
    let mut nums: Vec<f32> = Vec::new();
    let mut buf = String::new();
    for c in d.chars() {
        // An arc's two flags are single digits and may be written with no
        // separator after them (`a2 2 0 00-1.999-2`, `A5 5 0 0012 5`): a `0`
        // or `1` in a flag position is a whole argument on its own.
        let arc_flag = matches!(cmd, Some('a' | 'A'))
            && buf.is_empty()
            && matches!(nums.len() % 7, 3 | 4)
            && matches!(c, '0' | '1');
        if arc_flag {
            nums.push(if c == '1' { 1.0 } else { 0.0 });
        } else if c.is_ascii_alphabetic() {
            flush_num(&mut buf, &mut nums)?;
            if let Some(cmd) = cmd.take() {
                out.push((cmd, std::mem::take(&mut nums)));
            }
            cmd = Some(c);
        } else if c.is_ascii_whitespace() || c == ',' {
            flush_num(&mut buf, &mut nums)?;
        } else if (c == '+' || c == '-') && !buf.is_empty() && !buf.ends_with(['e', 'E']) {
            // SVG runs numbers together without a separator (`2.3-1.5`): a sign
            // after a finished number starts the next one.
            flush_num(&mut buf, &mut nums)?;
            buf.push(c);
        } else if c == '.' && buf.contains('.') {
            // A second dot ends the number (`-3.676.56` is `-3.676` `.56`).
            flush_num(&mut buf, &mut nums)?;
            buf.push(c);
        } else {
            buf.push(c);
        }
    }
    flush_num(&mut buf, &mut nums)?;
    if let Some(cmd) = cmd.take() {
        out.push((cmd, std::mem::take(&mut nums)));
    }
    Ok(out)
}

fn flatten_path(d: &str, tolerance: f32) -> Vec<SubPath> {
    let cmds = match tokenize(d) {
        Ok(c) => c,
        Err(_) => return Vec::new(),
    };
    let mut out: Vec<SubPath> = Vec::new();
    let mut points: Vec<(f32, f32)> = Vec::new();
    let mut cur = (0.0f32, 0.0f32);
    let mut start = (0.0f32, 0.0f32);
    let mut open = false;
    let mut explicit_closed = false;
    let mut last_cubic_ctrl: Option<(f32, f32)> = None;
    let mut last_quad_ctrl: Option<(f32, f32)> = None;

    for (raw, nums) in cmds {
        let abs = raw.is_ascii_uppercase();
        match raw.to_ascii_lowercase() {
            'm' => {
                finish_subpath(&mut out, &mut points, explicit_closed);
                explicit_closed = false;
                let mut it = nums.as_chunks::<2>().0.iter().copied();
                if let Some([x, y]) = it.next() {
                    cur = if abs { (x, y) } else { (cur.0 + x, cur.1 + y) };
                    start = cur;
                    points.push(cur);
                    open = true;
                    for [x, y] in it {
                        cur = if abs { (x, y) } else { (cur.0 + x, cur.1 + y) };
                        points.push(cur);
                    }
                }
            }
            'z' => {
                if open && !points.is_empty() {
                    if points.last().copied() != Some(start) {
                        points.push(start);
                    }
                    explicit_closed = true;
                    finish_subpath(&mut out, &mut points, explicit_closed);
                    explicit_closed = false;
                    cur = start;
                    open = false;
                }
            }
            'l' | 'h' | 'v' | 'c' | 's' | 'q' | 't' | 'a' => {
                if !open {
                    // A drawing command after `Z` (or at the head) starts a new
                    // subpath from the current point.
                    points.push(cur);
                    open = true;
                }
                match raw.to_ascii_lowercase() {
                    'l' => {
                        for &[x, y] in nums.as_chunks::<2>().0 {
                            cur = if abs { (x, y) } else { (cur.0 + x, cur.1 + y) };
                            points.push(cur);
                        }
                    }
                    'h' => {
                        for &x in &nums {
                            cur = if abs { (x, cur.1) } else { (cur.0 + x, cur.1) };
                            points.push(cur);
                        }
                    }
                    'v' => {
                        for &y in &nums {
                            cur = if abs { (cur.0, y) } else { (cur.0, cur.1 + y) };
                            points.push(cur);
                        }
                    }
                    'c' => {
                        for &[x1, y1, x2, y2, x, y] in nums.as_chunks::<6>().0 {
                            let p0 = cur;
                            let c1 = if abs {
                                (x1, y1)
                            } else {
                                (p0.0 + x1, p0.1 + y1)
                            };
                            let c2 = if abs {
                                (x2, y2)
                            } else {
                                (p0.0 + x2, p0.1 + y2)
                            };
                            cur = if abs { (x, y) } else { (p0.0 + x, p0.1 + y) };
                            flatten_cubic(p0, c1, c2, cur, tolerance, 0, &mut points);
                            last_cubic_ctrl = Some(c2);
                        }
                    }
                    's' => {
                        for &[x2, y2, x, y] in nums.as_chunks::<4>().0 {
                            let p0 = cur;
                            let c1 = reflect(last_cubic_ctrl, p0);
                            let c2 = if abs {
                                (x2, y2)
                            } else {
                                (p0.0 + x2, p0.1 + y2)
                            };
                            cur = if abs { (x, y) } else { (p0.0 + x, p0.1 + y) };
                            flatten_cubic(p0, c1, c2, cur, tolerance, 0, &mut points);
                            last_cubic_ctrl = Some(c2);
                        }
                    }
                    'q' => {
                        for &[x1, y1, x, y] in nums.as_chunks::<4>().0 {
                            let p0 = cur;
                            let q = if abs {
                                (x1, y1)
                            } else {
                                (p0.0 + x1, p0.1 + y1)
                            };
                            cur = if abs { (x, y) } else { (p0.0 + x, p0.1 + y) };
                            flatten_quad(p0, q, cur, tolerance, &mut points);
                            last_quad_ctrl = Some(q);
                        }
                    }
                    't' => {
                        for &[x, y] in nums.as_chunks::<2>().0 {
                            let p0 = cur;
                            let q = reflect(last_quad_ctrl, p0);
                            cur = if abs { (x, y) } else { (p0.0 + x, p0.1 + y) };
                            flatten_quad(p0, q, cur, tolerance, &mut points);
                            last_quad_ctrl = Some(q);
                        }
                    }
                    'a' => {
                        for &[rx, ry, rot, large, sweep, x, y] in nums.as_chunks::<7>().0 {
                            let p0 = cur;
                            cur = if abs { (x, y) } else { (p0.0 + x, p0.1 + y) };
                            let arc = arc_points(p0, rx, ry, rot, large, sweep, cur);
                            points.extend(arc.into_iter().skip(1));
                        }
                    }
                    _ => unreachable!(),
                }
            }
            _ => {} // an unknown command letter: ignore the segment
        }
    }
    finish_subpath(&mut out, &mut points, explicit_closed);
    out
}

fn finish_subpath(out: &mut Vec<SubPath>, points: &mut Vec<(f32, f32)>, explicit_closed: bool) {
    if points.len() < 2 {
        points.clear();
        return;
    }
    let coincident = points.first() == points.last();
    if explicit_closed && !coincident {
        points.push(points[0]);
    }
    let closed = explicit_closed || coincident;
    out.push(SubPath {
        points: std::mem::take(points),
        closed,
    });
}

fn reflect(prev: Option<(f32, f32)>, cur: (f32, f32)) -> (f32, f32) {
    match prev {
        Some(p) => (2.0 * cur.0 - p.0, 2.0 * cur.1 - p.1),
        None => cur,
    }
}

fn flatten_quad(
    p0: (f32, f32),
    q: (f32, f32),
    p2: (f32, f32),
    tolerance: f32,
    out: &mut Vec<(f32, f32)>,
) {
    // A quadratic to its equivalent cubic, then the cubic flattener.
    let c1 = (
        p0.0 + 2.0 / 3.0 * (q.0 - p0.0),
        p0.1 + 2.0 / 3.0 * (q.1 - p0.1),
    );
    let c2 = (
        p2.0 + 2.0 / 3.0 * (q.0 - p2.0),
        p2.1 + 2.0 / 3.0 * (q.1 - p2.1),
    );
    flatten_cubic(p0, c1, c2, p2, tolerance, 0, out);
}

fn flatten_cubic(
    p0: (f32, f32),
    p1: (f32, f32),
    p2: (f32, f32),
    p3: (f32, f32),
    tolerance: f32,
    depth: u32,
    out: &mut Vec<(f32, f32)>,
) {
    if depth >= 20 {
        out.push(p3);
        return;
    }
    let flat = pt_seg_dist(p1, p0, p3).max(pt_seg_dist(p2, p0, p3));
    if flat <= tolerance {
        out.push(p3);
        return;
    }
    let m01 = mid(p0, p1);
    let m12 = mid(p1, p2);
    let m23 = mid(p2, p3);
    let m012 = mid(m01, m12);
    let m123 = mid(m12, m23);
    let m = mid(m012, m123);
    flatten_cubic(p0, m01, m012, m, tolerance, depth + 1, out);
    flatten_cubic(m, m123, m23, p3, tolerance, depth + 1, out);
}

/// Samples an SVG arc (endpoint parametrisation) to line segments. The angular
/// step is fixed small enough that the chord error stays under the flatten
/// tolerance for the largest radii Lucide uses.
fn arc_points(
    p0: (f32, f32),
    rx: f32,
    ry: f32,
    rot_deg: f32,
    large: f32,
    sweep: f32,
    to: (f32, f32),
) -> Vec<(f32, f32)> {
    if rx == 0.0 || ry == 0.0 || p0 == to {
        return vec![to];
    }
    let rot = rot_deg.to_radians();
    let (dx2, dy2) = ((p0.0 - to.0) * 0.5, (p0.1 - to.1) * 0.5);
    let (x1p, y1p) = (
        dx2 * rot.cos() + dy2 * rot.sin(),
        -dx2 * rot.sin() + dy2 * rot.cos(),
    );
    let (mut rx, mut ry) = (rx.abs(), ry.abs());
    let lam = x1p * x1p / (rx * rx) + y1p * y1p / (ry * ry);
    if lam > 1.0 {
        let s = lam.sqrt();
        rx *= s;
        ry *= s;
    }
    let den = rx * rx * y1p * y1p + ry * ry * x1p * x1p;
    let coef = if large != sweep { 1.0 } else { -1.0 }
        * ((rx * rx * ry * ry - den).max(0.0) / den.max(1e-12))
            .max(0.0)
            .sqrt();
    let (cxp, cyp) = (coef * rx * y1p / ry, coef * -ry * x1p / rx);
    let (cx, cy) = (
        cxp * rot.cos() - cyp * rot.sin() + (p0.0 + to.0) * 0.5,
        cxp * rot.sin() + cyp * rot.cos() + (p0.1 + to.1) * 0.5,
    );
    let (v1x, v1y) = ((x1p - cxp) / rx, (y1p - cyp) / ry);
    let (v2x, v2y) = ((-x1p - cxp) / rx, (-y1p - cyp) / ry);
    let start_angle = v1y.atan2(v1x);
    let mut delta = v2y.atan2(v2x) - start_angle;
    if sweep == 0.0 && delta > 0.0 {
        delta -= TAU;
    }
    if sweep == 1.0 && delta < 0.0 {
        delta += TAU;
    }
    let n = ((delta.abs() / 0.2).ceil() as usize).clamp(4, 256);
    (0..=n)
        .map(|i| {
            let a = start_angle + delta * i as f32 / n as f32;
            (
                cx + rx * a.cos() * rot.cos() - ry * a.sin() * rot.sin(),
                cy + rx * a.cos() * rot.sin() + ry * a.sin() * rot.cos(),
            )
        })
        .collect()
}

fn mid(a: (f32, f32), b: (f32, f32)) -> (f32, f32) {
    ((a.0 + b.0) * 0.5, (a.1 + b.1) * 0.5)
}

fn len(a: (f32, f32), b: (f32, f32)) -> f32 {
    ((a.0 - b.0).powi(2) + (a.1 - b.1).powi(2)).sqrt()
}

fn pt_seg_dist(p: (f32, f32), a: (f32, f32), b: (f32, f32)) -> f32 {
    let (dx, dy) = (b.0 - a.0, b.1 - a.1);
    let len2 = dx * dx + dy * dy;
    if len2 < 1e-12 {
        return len(p, a);
    }
    let t = ((p.0 - a.0) * dx + (p.1 - a.1) * dy) / len2;
    let (px, py) = (a.0 + t * dx, a.1 + t * dy);
    len(p, (px, py))
}

// --- scene building ---

fn map_grid(p: (f32, f32)) -> (f32, f32) {
    (0.1 + p.0 / 24.0 * 0.8, 0.1 + p.1 / 24.0 * 0.8)
}

/// The lines laid for `detail`, longest first so the icon's main shape is
/// drawn before its details. Every line is kept unless the icon's hints cap
/// them at `Small`.
fn select_marks(marks: &[SubPath], small: bool, max_marks: usize) -> Vec<SubPath> {
    let mut kept = marks.to_vec();
    kept.sort_by(|a, b| b.length().total_cmp(&a.length()));
    if small {
        kept.truncate(max_marks);
    }
    kept
}

fn cross(o: (f32, f32), a: (f32, f32), b: (f32, f32)) -> f32 {
    (a.0 - o.0) * (b.1 - o.1) - (a.1 - o.1) * (b.0 - o.0)
}

/// Convex hull (Andrew's monotone chain), counter-clockwise, no repeated end.
fn convex_hull(points: &[(f32, f32)]) -> Vec<(f32, f32)> {
    let mut pts: Vec<(f32, f32)> = points.to_vec();
    pts.sort_by(|a, b| a.0.total_cmp(&b.0).then(a.1.total_cmp(&b.1)));
    pts.dedup();
    if pts.len() < 3 {
        return pts;
    }
    let mut hull: Vec<(f32, f32)> = Vec::with_capacity(pts.len() * 2);
    for pass in 0..2 {
        let floor = hull.len() + 1;
        let walk: Box<dyn Iterator<Item = &(f32, f32)>> = if pass == 0 {
            Box::new(pts.iter())
        } else {
            Box::new(pts.iter().rev())
        };
        for &p in walk {
            while hull.len() > floor && cross(hull[hull.len() - 2], hull[hull.len() - 1], p) <= 0.0
            {
                hull.pop();
            }
            hull.push(p);
        }
        hull.pop();
    }
    hull
}

/// Signed area of a polygon (shoelace), positive counter-clockwise.
fn polygon_area(poly: &[(f32, f32)]) -> f32 {
    let n = poly.len();
    (0..n)
        .map(|i| {
            let (a, b) = (poly[i], poly[(i + 1) % n]);
            a.0 * b.1 - b.0 * a.1
        })
        .sum::<f32>()
        * 0.5
}

/// Even-odd point-in-polygon.
fn inside(poly: &[(f32, f32)], p: (f32, f32)) -> bool {
    let n = poly.len();
    let mut hit = false;
    for i in 0..n {
        let (a, b) = (poly[i], poly[(i + 1) % n]);
        if (a.1 > p.1) != (b.1 > p.1) && p.0 < a.0 + (p.1 - a.1) / (b.1 - a.1) * (b.0 - a.0) {
            hit = !hit;
        }
    }
    hit
}

/// Distance from `c` (inside the convex `hull`) to the hull's edge along the
/// unit direction `d`; zero when the hull is degenerate along it.
fn hull_reach(hull: &[(f32, f32)], c: (f32, f32), d: (f32, f32)) -> f32 {
    let n = hull.len();
    let mut reach = 0.0f32;
    for i in 0..n {
        let (a, b) = (hull[i], hull[(i + 1) % n]);
        let e = (b.0 - a.0, b.1 - a.1);
        let den = d.0 * e.1 - d.1 * e.0;
        if den.abs() < 1e-9 {
            continue;
        }
        let ac = (a.0 - c.0, a.1 - c.1);
        let t = (ac.0 * e.1 - ac.1 * e.0) / den;
        let u = (ac.0 * d.1 - ac.1 * d.0) / den;
        if t >= 0.0 && (-1e-4..=1.0 + 1e-4).contains(&u) {
            reach = reach.max(t);
        }
    }
    reach
}

/// The underwash of an icon with no silhouette to speak of (a single line, a
/// few dots): the convex hull of everything it draws, pulled in a little,
/// shifted off-centre and wobbled by the seed, and never smaller than
/// [`WASH_MIN_RADIUS`], so there is still a pool of colour behind it.
fn hull_blob(style: &Style, subpaths: &[SubPath], scale: f32) -> Option<Vec<(f32, f32)>> {
    let points: Vec<(f32, f32)> = subpaths.iter().flat_map(|s| s.points.clone()).collect();
    if points.is_empty() {
        return None;
    }
    let hull = convex_hull(&points);
    let n = hull.len() as f32;
    let centre = hull
        .iter()
        .fold((0.0, 0.0), |c, p| (c.0 + p.0 / n, c.1 + p.1 / n));
    let mut rng = style.stream(0x1c0);
    let shift = (rng.next_signed() * 0.02, rng.next_signed() * 0.02);
    let phases = [
        rng.next_f32() * TAU,
        rng.next_f32() * TAU,
        rng.next_f32() * TAU,
    ];
    const SAMPLES: usize = 48;
    let reach: Vec<f32> = (0..SAMPLES)
        .map(|i| {
            let a = i as f32 / SAMPLES as f32 * TAU;
            hull_reach(&hull, centre, (a.cos(), a.sin()))
        })
        .collect();
    Some(
        (0..SAMPLES)
            .map(|i| {
                let a = i as f32 / SAMPLES as f32 * TAU;
                // Round the hull's corners: a brush does not turn on a point.
                let rounded = (0..5)
                    .map(|k| reach[(i + SAMPLES + k - 2) % SAMPLES])
                    .sum::<f32>()
                    / 5.0;
                let wobble = 1.0
                    + 0.07 * (2.0 * a + phases[0]).sin()
                    + 0.06 * (3.0 * a + phases[1]).sin()
                    + 0.05 * (5.0 * a + phases[2]).sin();
                let r = (rounded * WASH_INSET * wobble).max(WASH_MIN_RADIUS) * scale.max(0.0);
                (
                    (centre.0 + shift.0 + a.cos() * r).clamp(0.02, 0.98),
                    (centre.1 + shift.1 + a.sin() * r).clamp(0.02, 0.98),
                )
            })
            .collect(),
    )
}

/// Distance from `p` to the segment `a`-`b` (not to the line through them).
fn seg_dist(p: (f32, f32), a: (f32, f32), b: (f32, f32)) -> f32 {
    let (dx, dy) = (b.0 - a.0, b.1 - a.1);
    let len2 = dx * dx + dy * dy;
    if len2 < 1e-12 {
        return len(p, a);
    }
    let t = (((p.0 - a.0) * dx + (p.1 - a.1) * dy) / len2).clamp(0.0, 1.0);
    len(p, (a.0 + t * dx, a.1 + t * dy))
}

/// A disc-shaped dilation (`grow`) or erosion of a square boolean grid by
/// `cells`; outside the grid counts as empty.
fn morph(grid: &[bool], n: usize, cells: f32, grow: bool) -> Vec<bool> {
    let k = cells.ceil() as i32;
    let offsets: Vec<(i32, i32)> = (-k..=k)
        .flat_map(|dy| (-k..=k).map(move |dx| (dx, dy)))
        .filter(|&(dx, dy)| ((dx * dx + dy * dy) as f32) <= cells * cells)
        .collect();
    let at = |x: i32, y: i32| {
        x >= 0
            && y >= 0
            && (x as usize) < n
            && (y as usize) < n
            && grid[y as usize * n + x as usize]
    };
    (0..n * n)
        .map(|i| {
            let (x, y) = ((i % n) as i32, (i / n) as i32);
            let mut hits = offsets.iter().map(|&(dx, dy)| at(x + dx, y + dy));
            if grow {
                hits.any(|h| h)
            } else {
                hits.all(|h| h)
            }
        })
        .collect()
}

/// The largest 4-connected region of `grid`, alone, and its cell count.
fn largest_region(grid: &[bool], n: usize) -> (Vec<bool>, usize) {
    let mut label = vec![0usize; n * n];
    let mut best = (0usize, 0usize);
    let mut next = 0usize;
    for seed in 0..n * n {
        if !grid[seed] || label[seed] != 0 {
            continue;
        }
        next += 1;
        let mut size = 0usize;
        let mut stack = vec![seed];
        label[seed] = next;
        while let Some(i) = stack.pop() {
            size += 1;
            let (x, y) = (i % n, i / n);
            let mut visit = |j: usize| {
                if grid[j] && label[j] == 0 {
                    label[j] = next;
                    stack.push(j);
                }
            };
            if x > 0 {
                visit(i - 1);
            }
            if x + 1 < n {
                visit(i + 1);
            }
            if y > 0 {
                visit(i - n);
            }
            if y + 1 < n {
                visit(i + n);
            }
        }
        if size > best.1 {
            best = (next, size);
        }
    }
    (
        label.iter().map(|&l| l != 0 && l == best.0).collect(),
        best.1,
    )
}

/// The outer boundary of the one region in `grid`, as cell coordinates in
/// order (Moore-neighbour tracing from the first cell in row order).
fn trace_boundary(grid: &[bool], n: usize) -> Vec<(i32, i32)> {
    // The eight neighbours clockwise on a y-down grid, from west.
    const RING: [(i32, i32); 8] = [
        (-1, 0),
        (-1, -1),
        (0, -1),
        (1, -1),
        (1, 0),
        (1, 1),
        (0, 1),
        (-1, 1),
    ];
    let at = |x: i32, y: i32| {
        x >= 0
            && y >= 0
            && (x as usize) < n
            && (y as usize) < n
            && grid[y as usize * n + x as usize]
    };
    let Some(first) = grid.iter().position(|&c| c) else {
        return Vec::new();
    };
    let start = ((first % n) as i32, (first / n) as i32);
    let mut out = vec![start];
    let (mut cur, mut back) = (start, 0usize);
    for _ in 0..8 * n * n {
        let Some(step) = (1..=8).find(|k| {
            let (dx, dy) = RING[(back + k) % 8];
            at(cur.0 + dx, cur.1 + dy)
        }) else {
            break;
        };
        let dir = (back + step) % 8;
        let empty = (cur.0 + RING[(dir + 7) % 8].0, cur.1 + RING[(dir + 7) % 8].1);
        cur = (cur.0 + RING[dir].0, cur.1 + RING[dir].1);
        // The cell examined just before the hit is empty and neighbours the
        // new cell: the next search starts from it.
        back = RING
            .iter()
            .position(|&(dx, dy)| (cur.0 + dx, cur.1 + dy) == empty)
            .unwrap_or((dir + 4) % 8);
        if cur == start {
            break;
        }
        out.push(cur);
    }
    out
}

/// The loose underwash's outline. The silhouette is everything the icon
/// encloses or draws close together: each subpath closed across its ends,
/// plus the paper within a brush's reach of any stroke, closed up across the
/// gaps between neighbouring strokes and pulled back in to about the lines
/// themselves, so a lone line (a flag's pole, a pin) gets no colour and a
/// concave icon keeps its bays. The largest piece is then smoothed, shifted
/// and wobbled by the seed so it overshoots the lines in one place and falls
/// short of them in another, the way a wash laid quickly with a big brush
/// does. An icon too thin to enclose anything falls back to [`hull_blob`].
fn wash_blob(style: &Style, subpaths: &[SubPath], scale: f32) -> Option<Vec<(f32, f32)>> {
    if subpaths.iter().all(|s| s.points.is_empty()) {
        return None;
    }
    let n = WASH_GRID;
    let cell = 1.0 / n as f32;
    let centre_of = |i: usize| ((i % n) as f32 + 0.5, (i / n) as f32 + 0.5);
    let near: Vec<bool> = (0..n * n)
        .map(|i| {
            let (cx, cy) = centre_of(i);
            let p = (cx * cell, cy * cell);
            subpaths.iter().any(|s| {
                (s.points.len() >= 3 && inside(&s.points, p))
                    || s.points
                        .windows(2)
                        .any(|w| seg_dist(p, w[0], w[1]) < WASH_REACH)
                    || (s.points.len() == 1 && len(p, s.points[0]) < WASH_REACH)
            })
        })
        .collect();
    let closed = morph(&near, n, WASH_CLOSE / cell, true);
    let pulled = morph(
        &closed,
        n,
        (WASH_CLOSE + WASH_REACH + WASH_PULL) / cell,
        false,
    );
    let (region, cells) = largest_region(&pulled, n);
    let least = std::f32::consts::PI * WASH_MIN_RADIUS * WASH_MIN_RADIUS / (cell * cell);
    let ring = trace_boundary(&region, n);
    if (cells as f32) < least || ring.len() < 8 {
        return hull_blob(style, subpaths, scale);
    }
    let mut outline: Vec<(f32, f32)> = ring
        .iter()
        .map(|&(x, y)| ((x as f32 + 0.5) * cell, (y as f32 + 0.5) * cell))
        .collect();
    // Take the staircase out and round the corners: a brush does not turn on
    // a point.
    for _ in 0..3 {
        let m = outline.len();
        outline = (0..m)
            .map(|i| {
                let (a, b, c) = (outline[(i + m - 1) % m], outline[i], outline[(i + 1) % m]);
                ((a.0 + 2.0 * b.0 + c.0) / 4.0, (a.1 + 2.0 * b.1 + c.1) / 4.0)
            })
            .collect();
    }
    let outline: Vec<(f32, f32)> = outline.into_iter().step_by(2).collect();
    let m = outline.len();
    let centre = outline.iter().fold((0.0, 0.0), |c, p| {
        (c.0 + p.0 / m as f32, c.1 + p.1 / m as f32)
    });
    let outward = if polygon_area(&outline) >= 0.0 {
        1.0
    } else {
        -1.0
    };
    let mut rng = style.stream(0x1c0);
    let shift = (rng.next_signed() * 0.015, rng.next_signed() * 0.015);
    let phases = [
        rng.next_f32() * TAU,
        rng.next_f32() * TAU,
        rng.next_f32() * TAU,
    ];
    let scale = scale.max(0.0);
    Some(
        (0..m)
            .map(|i| {
                let (a, b, c) = (outline[(i + m - 1) % m], outline[i], outline[(i + 1) % m]);
                let (tx, ty) = (c.0 - a.0, c.1 - a.1);
                let tl = (tx * tx + ty * ty).sqrt().max(1e-6);
                let (nx, ny) = (ty / tl * outward, -tx / tl * outward);
                let t = i as f32 / m as f32 * TAU;
                let wobble = WASH_WOBBLE
                    * (0.5 * (2.0 * t + phases[0]).sin()
                        + 0.45 * (3.0 * t + phases[1]).sin()
                        + 0.4 * (5.0 * t + phases[2]).sin());
                let (x, y) = (b.0 + nx * wobble, b.1 + ny * wobble);
                (
                    (centre.0 + shift.0 + (x - centre.0) * scale).clamp(0.02, 0.98),
                    (centre.1 + shift.1 + (y - centre.1) * scale).clamp(0.02, 0.98),
                )
            })
            .collect(),
    )
}

/// Arc lengths along a polyline, one per point.
fn arc_lengths(points: &[(f32, f32)]) -> Vec<f32> {
    let mut at = 0.0;
    let mut out = Vec::with_capacity(points.len());
    for (i, p) in points.iter().enumerate() {
        if i > 0 {
            at += len(points[i - 1], *p);
        }
        out.push(at);
    }
    out
}

/// The point `s` along a polyline whose arc lengths are `cum`.
fn point_at(points: &[(f32, f32)], cum: &[f32], s: f32) -> (f32, f32) {
    let s = s.clamp(0.0, *cum.last().unwrap_or(&0.0));
    let i = cum.partition_point(|&c| c < s).clamp(1, points.len() - 1);
    let span = (cum[i] - cum[i - 1]).max(1e-9);
    let t = ((s - cum[i - 1]) / span).clamp(0.0, 1.0);
    let (a, b) = (points[i - 1], points[i]);
    (a.0 + (b.0 - a.0) * t, a.1 + (b.1 - a.1) * t)
}

/// The stretch of a polyline from arc length `from` to `to`, in that order
/// (backwards when `to < from`).
fn slice_path(points: &[(f32, f32)], cum: &[f32], from: f32, to: f32) -> Vec<(f32, f32)> {
    let (lo, hi) = (from.min(to), from.max(to));
    let mut out = vec![point_at(points, cum, lo)];
    out.extend(
        points
            .iter()
            .zip(cum)
            .filter(|&(_, &c)| c > lo + 1e-5 && c < hi - 1e-5)
            .map(|(p, _)| *p),
    );
    out.push(point_at(points, cum, hi));
    if to < from {
        out.reverse();
    }
    out
}

/// Arc lengths at which a polyline turns: where its direction changes by
/// more than [`TURN_ANGLE`] across [`TURN_WINDOW`] either side, sharpest
/// first and no two closer than the window is wide.
fn turns(points: &[(f32, f32)], cum: &[f32]) -> Vec<f32> {
    let total = *cum.last().unwrap_or(&0.0);
    let mut found: Vec<(f32, f32)> = cum
        .iter()
        .copied()
        .filter(|&s| s >= TURN_WINDOW && s <= total - TURN_WINDOW)
        .filter_map(|s| {
            let (a, b, c) = (
                point_at(points, cum, s - TURN_WINDOW),
                point_at(points, cum, s),
                point_at(points, cum, s + TURN_WINDOW),
            );
            let (u, v) = ((b.0 - a.0, b.1 - a.1), (c.0 - b.0, c.1 - b.1));
            let angle = (u.0 * v.1 - u.1 * v.0).atan2(u.0 * v.0 + u.1 * v.1).abs();
            (angle > TURN_ANGLE).then_some((angle, s))
        })
        .collect();
    found.sort_by(|a, b| b.0.total_cmp(&a.0));
    let mut kept: Vec<f32> = Vec::new();
    for (_, s) in found {
        if kept.iter().all(|k| (k - s).abs() > 2.0 * TURN_WINDOW) {
            kept.push(s);
        }
    }
    kept.sort_by(f32::total_cmp);
    kept
}

/// Where along a line the brush dwells, as `(arc length, direction)`: it
/// lands at the start and lifts at the end, slows through every turn, and on
/// a long plain run is pressed down once more at a seeded place. Each is a
/// pool that narrows away in `direction` (`1.0` forwards, `-1.0` back).
fn pools(points: &[(f32, f32)], cum: &[f32], rng: &mut SeedStream) -> Vec<(f32, f32)> {
    let total = *cum.last().unwrap_or(&0.0);
    let mut out = vec![(0.0, 1.0)];
    let corners = turns(points, cum);
    let mut anchors = vec![0.0];
    anchors.extend(&corners);
    anchors.push(total);
    for w in anchors.windows(2) {
        if w[1] - w[0] > RELOAD_RUN {
            out.push((w[0] + (w[1] - w[0]) * (0.35 + 0.3 * rng.next_f32()), 1.0));
        }
    }
    for s in corners {
        out.push((s, 1.0));
        out.push((s, -1.0));
    }
    out.push((total, -1.0));
    out
}

/// Indices of the closed subpaths that sit wholly inside a larger closed one
/// and are small beside it: the only solidity a stroke-only icon states.
fn enclosed_details(subpaths: &[SubPath]) -> Vec<usize> {
    let closed: Vec<usize> = (0..subpaths.len())
        .filter(|&i| subpaths[i].closed && subpaths[i].points.len() >= 3)
        .collect();
    closed
        .iter()
        .copied()
        .filter(|&i| {
            let area = polygon_area(&subpaths[i].points).abs();
            closed.iter().any(|&j| {
                j != i
                    && area <= polygon_area(&subpaths[j].points).abs() * TINT_MAX_AREA_SHARE
                    && subpaths[i]
                        .points
                        .iter()
                        .all(|&p| inside(&subpaths[j].points, p))
            })
        })
        .collect()
}

/// A subpath as a brush path: a closed one returns to its first point so the
/// line joins up.
fn stroke_path(sub: &SubPath, frame: &Frame) -> Vec<Point> {
    let mut path: Vec<Point> = sub.points.iter().map(|&(x, y)| frame.pt(x, y)).collect();
    if sub.closed && sub.points.first() != sub.points.last() {
        path.push(path[0]);
    }
    path
}

/// The ink-and-wash mapping: every subpath as a brush line in `mark_role` at
/// about the Lucide stroke width, set, and a loose pale wash in `body_role`
/// flooded over the icon's silhouette behind them. Small closed shapes
/// enclosed by a larger one, and the subpaths `hints.fill` names, take a
/// second tint in `tint_role` between the two. `hints` tunes all of that per
/// icon; `hints.ink_first = false` lays the wash first and dries it instead.
pub(crate) fn svg_icon(
    style: &Style,
    palette: &Palette,
    name: &str,
    elements: &[IconNode],
    hints: &IconHints,
) -> Scene {
    let frame = Frame::new(SQUARE);
    let wash_pigment = role(palette, hints.body_role);
    let line_pigment = role(palette, hints.mark_role);
    let tint_pigment = role(palette, hints.tint_role);
    let small = !style.fine();
    let mut subpaths: Vec<SubPath> = elements
        .iter()
        .flat_map(|e| e.flatten(FLATTEN_TOLERANCE))
        .collect();
    for s in &mut subpaths {
        for p in &mut s.points {
            *p = map_grid(*p);
        }
    }
    let blob = if hints.wash {
        wash_blob(style, &subpaths, hints.wash_scale)
    } else {
        None
    };
    let mut tinted: Vec<usize> = hints
        .fill
        .iter()
        .copied()
        .filter(|&i| i < subpaths.len() && subpaths[i].points.len() >= 3)
        .collect();
    if hints.tint {
        tinted.extend(enclosed_details(&subpaths));
    }
    tinted.sort_unstable();
    tinted.dedup();

    // The underwash: pale and wet inside a soft-edged stencil, so it pools
    // and creeps a little past its outline. Leaves its mask set.
    let lay_wash = |p: &mut Painting, at: f32| {
        let Some(blob) = &blob else { return };
        stencil_body(
            p,
            &frame,
            style,
            &Shape(blob.clone()),
            WASH_FEATHER,
            wash_pigment,
            WASH_CONCENTRATION,
            at,
        );
        for &(cx, cy, r) in &hints.holes {
            let (x, y) = map_grid((cx, cy));
            p.at(
                at + 0.02,
                lift(vec![frame.pt(x, y)], r * 0.8 / 24.0, 1.0, 0.3),
            );
        }
    };
    // The second tint, each inside its own outline and dry before the next
    // stencil replaces its mask.
    let lay_tints = |p: &mut Painting, from: f32, span: f32| {
        for (k, &i) in tinted.iter().enumerate() {
            let at = from + span * k as f32 / tinted.len() as f32;
            let dry = at + span / tinted.len() as f32 * 0.9;
            stencil_body(
                p,
                &frame,
                style,
                &Shape(subpaths[i].points.clone()),
                0.01,
                tint_pigment,
                TINT_CONCENTRATION,
                at,
            );
            p.dry(dry).clear_mask(dry);
        }
    };
    // The ink: every subpath as a brush line, drier and darker than the wash.
    // The body of a line is one thin translucent stroke; over it, wherever
    // the brush dwells (see `pools`), a second stroke starts at full width
    // and narrows to nothing along the line, so the line swells and darkens
    // at its ends and turns and runs lighter between them. At `Small` a line
    // is the body alone, a few cells wide.
    let lay_lines = |p: &mut Painting, from: f32, span: f32| {
        let half_width = 0.8 / 24.0 * hints.mark_radius.max(0.0);
        let lines = select_marks(&subpaths, small, hints.small_marks);
        let mut rng = style.stream(0x1c1);
        for (i, line) in lines.iter().enumerate() {
            let at = from + span * i as f32 / lines.len().max(1) as f32;
            let weight = 1.0 + rng.next_signed() * 0.07;
            let lean = rng.next_signed() * if line.closed { 0.05 } else { 0.14 };
            let density = 1.0 + rng.next_signed() * 0.1;
            let dot = line.length() <= DOT_LENGTH;
            // Too short to swell and thin again (a pin, a tick): one dab of
            // the brush, between body and pool in width and tone. A pool on
            // it would be a ball on a stick.
            let dab = dot || line.length() < POOL_LENGTH;
            let (share, conc) = if small {
                (SMALL_LINE_RADIUS_SHARE, SMALL_LINE_CONCENTRATION)
            } else if dab {
                (
                    (LINE_RADIUS_SHARE + POOL_RADIUS_SHARE) * 0.5,
                    LINE_CONCENTRATION + POOL_CONCENTRATION * 0.6,
                )
            } else {
                (LINE_RADIUS_SHARE, LINE_CONCENTRATION)
            };
            let r = half_width * share * if dot { 1.2 } else { weight };
            p.at(
                at,
                tapered(
                    stroke_path(line, &frame),
                    (r * (1.0 + lean), r * (1.0 - lean)),
                    line_pigment,
                    style.conc(conc * density),
                    style.water(LINE_WATER),
                    LINE_SOFTNESS,
                ),
            );
            if small || dab {
                continue;
            }
            let mut points = line.points.clone();
            if line.closed && points.first() != points.last() {
                points.push(points[0]);
            }
            let cum = arc_lengths(&points);
            let total = *cum.last().unwrap_or(&0.0);
            for (s, direction) in pools(&points, &cum, &mut rng) {
                let reach = (POOL_LENGTH * (0.7 + 0.6 * rng.next_f32())).min(total * 0.8);
                let pool = slice_path(&points, &cum, s, s + direction * reach);
                let r = half_width * POOL_RADIUS_SHARE * (1.0 + rng.next_signed() * 0.12);
                p.at(
                    at,
                    tapered(
                        pool.iter().map(|&(x, y)| frame.pt(x, y)).collect(),
                        (r, r * POOL_TIP),
                        line_pigment,
                        style.conc(POOL_CONCENTRATION * (1.0 + rng.next_signed() * 0.25)),
                        style.water(LINE_WATER),
                        LINE_SOFTNESS,
                    ),
                );
            }
        }
    };

    let mut p = Painting::new(style.ticks(400));
    if hints.ink_first {
        // Pen, then wash: the lines are set before any colour is laid, so
        // the wash can stay wet over them and settle through the tail.
        lay_lines(&mut p, 0.02, 0.24);
        p.dry(0.3);
        lay_tints(&mut p, 0.32, 0.12);
        lay_wash(&mut p, 0.46);
    } else {
        // Wash, then pen. The wash has to be bone dry under the lines: a line
        // laid into a damp wash feathers into it and a 48 px icon is lost.
        // The settle takes most of the film down gradually so the `DryAll`
        // has little left to set at once.
        lay_wash(&mut p, 0.02);
        if blob.is_some() {
            p.glaze(0.3, 0.1).dry(0.3).clear_mask(0.3);
        }
        lay_tints(&mut p, 0.32, 0.24);
        lay_lines(&mut p, 0.6, 0.24);
    }
    p.settle(0.88, 3.0);
    style.scene(
        &format!("lucide-{name}"),
        palette,
        SQUARE,
        Paper::cold_press(style.seed()),
        p.finish(),
    )
}

/// Convenience wrapper over [`svg_icon`] for callers outside the crate: builds
/// the [`Style`] from the catalogue arguments and choreographs the scene.
#[allow(clippy::too_many_arguments)]
pub fn svg_icon_scene(
    name: &str,
    elements: &[IconNode],
    seed: Seed,
    palette: &Palette,
    intensity: f32,
    detail: DetailLevel,
    background: Background,
    sim_resolution: Option<u32>,
    hints: &IconHints,
) -> Scene {
    let style = style_for(seed, intensity, detail, background, sim_resolution);
    let mut scene = svg_icon(&style, palette, name, elements, hints);
    choreograph_scene(&mut scene, &style.choreography());
    scene
}

#[cfg(test)]
mod tests {
    use super::*;
    use water_ui_core::domain::{BrushStroke, Operation};

    #[test]
    fn tokenizes_mixed_absolute_and_relative() {
        let cmds = tokenize("M12 6v6l4 2").unwrap();
        assert_eq!(
            cmds,
            vec![
                ('M', vec![12.0, 6.0]),
                ('v', vec![6.0]),
                ('l', vec![4.0, 2.0])
            ]
        );
    }

    #[test]
    fn flattens_the_clock_hand() {
        let s = flatten_path("M12 6v6l4 2", 0.25);
        assert_eq!(s.len(), 1);
        assert!(!s[0].closed);
        let p = &s[0].points;
        assert_eq!(p[0], (12.0, 6.0));
        assert_eq!(p[1], (12.0, 12.0));
        assert_eq!(p[2], (16.0, 14.0));
    }

    #[test]
    fn flattens_a_relative_arc() {
        let s = flatten_path("M4 9a5 5 0 0 1 8 4", 0.25);
        assert_eq!(s.len(), 1);
        let p = &s[0].points;
        assert_eq!(p[0], (4.0, 9.0));
        assert!(p.len() >= 4, "arc is flattened, not a chord");
        assert!(!s[0].closed);
        let last = p.last().unwrap();
        assert!((last.0 - 12.0).abs() < 1e-3 && (last.1 - 13.0).abs() < 1e-3);
    }

    #[test]
    fn arc_flags_need_no_separator() {
        // Minified path data runs the flags into the next number.
        let spaced = flatten_path("M20 19A2 2 0 0 0 22 17V5a2 2 0 0 0 -2 -2", 0.25);
        let packed = flatten_path("M20 19A2 2 0 0022 17V5a2 2 0 00-2-2", 0.25);
        assert_eq!(packed, spaced);
        let last = *packed[0].points.last().unwrap();
        assert!((last.0 - 20.0).abs() < 1e-3 && (last.1 - 3.0).abs() < 1e-3);
        assert_eq!(
            tokenize("a5 5 0 014 2").unwrap(),
            vec![('a', vec![5.0, 5.0, 0.0, 0.0, 1.0, 4.0, 2.0])]
        );
        // A radius or coordinate that starts with 0 or 1 is still a number.
        assert_eq!(
            tokenize("A10 1.5 0 1 0 12 0.5").unwrap(),
            vec![('A', vec![10.0, 1.5, 0.0, 1.0, 0.0, 12.0, 0.5])]
        );
    }

    #[test]
    fn flattens_s_and_t_chains() {
        let s = flatten_path("M0 0C4 0 4 4 8 4S12 8 16 8", 0.25);
        assert_eq!(s[0].points[0], (0.0, 0.0));
        assert_eq!(*s[0].points.last().unwrap(), (16.0, 8.0));
        assert!(s[0].points.len() > 4, "smooth chain is curved");
        let q = flatten_path("M0 8Q4 4 8 8T16 8", 0.25);
        assert_eq!(*q[0].points.last().unwrap(), (16.0, 8.0));
        assert!(q[0].points.len() > 4, "quadratic chain is curved");
    }

    #[test]
    fn an_implicit_close_subpath_closes() {
        let s = flatten_path("M2 9.5L22 9.5c0 2.3-1.5 4-3 5.5L2 9.5", 0.25);
        assert!(s[0].closed);
        assert_eq!(s[0].points.first(), s[0].points.last());
    }

    #[test]
    fn z_closes_explicitly_and_splits_subpaths() {
        let s = flatten_path("M0 0L10 0L10 10Z", 0.25);
        assert_eq!(s.len(), 1);
        assert!(s[0].closed);
        assert_eq!(s[0].points.first(), s[0].points.last());
        // A `z` in the middle ends one subpath; the commands after start another.
        let two = flatten_path("M19 8l3 8a5 5 0 0 1-6 0zV7", 0.25);
        assert_eq!(two.len(), 2);
        assert!(two[0].closed);
        assert!(!two[1].closed);
    }

    #[test]
    fn moves_split_subpaths() {
        let s = flatten_path("M0 0L1 0M5 5L6 5", 0.25);
        assert_eq!(s.len(), 2);
        assert_eq!(s[1].points[0], (5.0, 5.0));
    }

    #[test]
    fn parses_every_element_kind() {
        let json = r#"[["circle",{"cx":"12","cy":"12","r":"10"}],["rect",{"x":"2","y":"4","width":"18","height":"18","rx":"2"}],["line",{"x1":"6","y1":"6","x2":"6.01","y2":"6"}],["ellipse",{"cx":"12","cy":"5","rx":"9","ry":"3"}],["polyline",{"points":"0,0 24,0 24,24"}],["polygon",{"points":"0,0 24,0 24,24"}],["path",{"d":"M12 6v6l4 2"}]]"#;
        let nodes = parse_icon_elements(json).unwrap();
        assert_eq!(nodes.len(), 7);
        assert!(matches!(
            &nodes[0],
            IconNode::Circle {
                cx: 12.0,
                r: 10.0,
                ..
            }
        ));
        assert!(matches!(
            &nodes[1],
            IconNode::Rect {
                width: 18.0,
                rx: 2.0,
                ..
            }
        ));
        assert!(matches!(&nodes[2], IconNode::Line { x1: 6.0, .. }));
        assert!(matches!(&nodes[3], IconNode::Ellipse { ry: 3.0, .. }));
        assert_eq!(nodes[4].flatten(0.25).len(), 1);
        assert!(nodes[5].flatten(0.25)[0].closed);
        assert_eq!(nodes[6].flatten(0.25)[0].points.len(), 3);
    }

    #[test]
    fn parse_errors_are_typed() {
        assert!(matches!(
            parse_icon_elements("[["),
            Err(IconParseError::Json(_))
        ));
        assert!(matches!(
            parse_icon_elements(r#"[["path",{}]]"#),
            Err(IconParseError::MissingAttribute(d)) if d == "d"
        ));
        assert!(matches!(
            parse_icon_elements(r#"[["blob",{}]]"#),
            Err(IconParseError::UnknownElement(_))
        ));
    }

    #[test]
    fn every_line_is_kept_at_small_unless_the_hints_cap_them() {
        let short = SubPath {
            points: vec![(0.2, 0.2), (0.22, 0.2)],
            closed: false,
        };
        let long = SubPath {
            points: vec![(0.2, 0.2), (0.6, 0.2)],
            closed: false,
        };
        let marks = [short.clone(), long.clone()];
        // Longest first, so the main shape is drawn before its details.
        assert_eq!(
            select_marks(&marks, false, 1),
            vec![long.clone(), short.clone()],
            "the cap applies at Small only"
        );
        assert_eq!(
            select_marks(&marks, true, IconHints::default().small_marks),
            vec![long.clone(), short],
            "a short mark is a pin or a dot, not noise"
        );
        assert_eq!(select_marks(&marks, true, 1), vec![long]);
    }

    #[test]
    fn hints_json_round_trips_through_camel_case() {
        let doc = IconHintsDoc {
            fill: vec![1, 3],
            mark_radius: Some(1.4),
            small_marks: Some(3),
            holes: vec![[7.5, 15.5, 2.2]],
            body_role: Some("accent".into()),
            mark_role: Some("glow".into()),
            tint_role: Some("base_wash".into()),
            wash: Some(false),
            wash_scale: Some(0.8),
            tint: Some(false),
            ink_first: Some(true),
        };
        let json = serde_json::to_string(&doc).unwrap();
        assert!(json.contains("\"markRadius\""));
        assert!(json.contains("\"smallMarks\""));
        assert!(json.contains("\"tintRole\""));
        assert!(json.contains("\"washScale\""));
        assert!(json.contains("\"inkFirst\""));
        let hints = parse_icon_hints(&json).unwrap();
        assert_eq!(hints.fill, vec![1, 3]);
        assert_eq!(hints.mark_radius, 1.4);
        assert_eq!(hints.small_marks, 3);
        assert_eq!(hints.holes, vec![(7.5, 15.5, 2.2)]);
        assert_eq!(hints.body_role, PigmentRole::Accent);
        assert_eq!(hints.mark_role, PigmentRole::Glow);
        assert_eq!(hints.tint_role, PigmentRole::BaseWash);
        assert!(!hints.wash);
        assert_eq!(hints.wash_scale, 0.8);
        assert!(!hints.tint);
        assert!(hints.ink_first);
        let back: IconHintsDoc = serde_json::from_str(&json).unwrap();
        assert_eq!(back, doc);
        assert!(matches!(
            parse_icon_hints(r#"{"markRole":"neon"}"#),
            Err(IconParseError::Role(role)) if role == "neon"
        ));
    }

    #[test]
    fn empty_hints_json_yields_the_default() {
        assert_eq!(parse_icon_hints("").unwrap(), IconHints::default());
        assert_eq!(parse_icon_hints("{}").unwrap(), IconHints::default());
    }

    const DATABASE: &str = r#"[["ellipse",{"cx":"12","cy":"5","rx":"9","ry":"3"}],["path",{"d":"M3 5V19A9 3 0 0 0 21 19V5"}],["path",{"d":"M3 12A9 3 0 0 0 21 12"}]]"#;
    const CPU_BODY: &str = r#"[["rect",{"x":"4","y":"4","width":"16","height":"16","rx":"2"}],["rect",{"x":"8","y":"8","width":"8","height":"8","rx":"1"}],["path",{"d":"M12 2v2"}]]"#;

    fn large_icon(json: &str, hints: &IconHints) -> Scene {
        let elements = parse_icon_elements(json).unwrap();
        let style = Style::new(Seed(7), 0.7, DetailLevel::Large);
        svg_icon(&style, &Palette::moonlight(), "icon", &elements, hints)
    }

    fn masks(scene: &Scene) -> usize {
        scene
            .timeline
            .events
            .iter()
            .filter(|e| matches!(&e.op, Operation::SetMask(_)))
            .count()
    }

    /// The lines among `strokes(scene, Shadow)`: one per subpath. A pool
    /// narrows to a point; a line keeps its width.
    fn lines(scene: &Scene) -> Vec<(u32, &BrushStroke)> {
        strokes(scene, PigmentRole::Shadow)
            .into_iter()
            .filter(|(_, s)| s.radius.start.min(s.radius.end) > s.radius.max() * 0.5)
            .collect()
    }

    const WASH_FIRST: IconHints = IconHints {
        fill: Vec::new(),
        mark_radius: MARK_RADIUS_FACTOR,
        small_marks: usize::MAX,
        holes: Vec::new(),
        body_role: PigmentRole::BaseWash,
        mark_role: PigmentRole::Shadow,
        tint_role: PigmentRole::Accent,
        wash: true,
        wash_scale: 1.0,
        tint: true,
        ink_first: false,
    };

    /// The brush strokes laid in `role`, with their ticks.
    fn strokes(scene: &Scene, role: PigmentRole) -> Vec<(u32, &BrushStroke)> {
        let pigment = scene.palette.index_of(role).unwrap();
        scene
            .timeline
            .events
            .iter()
            .filter_map(|e| match &e.op {
                Operation::Brush(s) if s.pigment == pigment => Some((e.at_tick, s)),
                _ => None,
            })
            .collect()
    }

    #[test]
    fn every_subpath_is_drawn_as_a_line_and_none_is_filled() {
        // One closed ellipse and two open paths: the old mapping stencilled
        // the ellipse as a body and laid the other two as marks.
        let scene = large_icon(DATABASE, &IconHints::default());
        assert_eq!(masks(&scene), 1, "the wash is the only stencil");
        let lines = lines(&scene);
        assert_eq!(lines.len(), 3, "closed and open subpaths alike");
        let lucide_half_width = 0.8 / 24.0;
        for (_, stroke) in strokes(&scene, PigmentRole::Shadow) {
            assert!(
                stroke.radius.max() <= lucide_half_width * 1.1,
                "no stroke is wider than the Lucide stroke, was {:?}",
                stroke.radius
            );
        }
        for (_, line) in &lines {
            assert!(
                line.radius.max() >= lucide_half_width * 0.5,
                "a line's body is still a line, was {:?}",
                line.radius
            );
        }
        let closed = lines
            .iter()
            .filter(|(_, l)| l.path.first() == l.path.last())
            .count();
        assert_eq!(closed, 1, "the ellipse is an outline that joins up");
    }

    #[test]
    fn a_line_swells_and_darkens_where_the_brush_dwells() {
        // An L: a landing, one turn, a lift.
        let corner = r#"[["path",{"d":"M6 6H18V18"}]]"#;
        let scene = large_icon(corner, &IconHints::default());
        let all = strokes(&scene, PigmentRole::Shadow);
        let body = lines(&scene);
        assert_eq!(body.len(), 1);
        let body = body[0].1;
        let pools: Vec<&BrushStroke> = all
            .iter()
            .map(|(_, s)| *s)
            .filter(|s| s.radius.start.min(s.radius.end) <= s.radius.max() * 0.5)
            .collect();
        assert_eq!(pools.len(), 4, "landing, both sides of the turn, lift");
        let turn = Frame::new(SQUARE).pt(map_grid((18.0, 6.0)).0, map_grid((18.0, 6.0)).1);
        let near = |a: Point, b: Point| (a.x - b.x).abs() < 1e-3 && (a.y - b.y).abs() < 1e-3;
        let starts: Vec<Point> = pools.iter().map(|s| s.path[0]).collect();
        assert!(near(starts[0], body.path[0]), "the landing");
        assert_eq!(starts.iter().filter(|&&p| near(p, turn)).count(), 2);
        assert!(near(*starts.last().unwrap(), *body.path.last().unwrap()));
        for pool in &pools {
            assert!(
                pool.radius.start > body.radius.max() * 1.15,
                "wider than the body"
            );
            assert!(
                pool.radius.end < body.radius.max() * 0.3,
                "and narrowing away"
            );
        }
        assert!(
            body.concentration < style_conc_of_a_marker(),
            "the body is a translucent glaze"
        );
        // A long plain run gets the brush pressed down once more.
        let run = large_icon(r#"[["path",{"d":"M2 12H22"}]]"#, &IconHints::default());
        assert_eq!(
            strokes(&run, PigmentRole::Shadow).len() - lines(&run).len(),
            3
        );
        // A pin is one dab; at Small every line is.
        let pin = large_icon(r#"[["path",{"d":"M12 2v2"}]]"#, &IconHints::default());
        assert_eq!(strokes(&pin, PigmentRole::Shadow).len(), 1);
        let elements = parse_icon_elements(corner).unwrap();
        let small = svg_icon(
            &Style::new(Seed(7), 0.7, DetailLevel::Small),
            &Palette::moonlight(),
            "icon",
            &elements,
            &IconHints::default(),
        );
        let small_strokes = strokes(&small, PigmentRole::Shadow);
        assert_eq!(small_strokes.len(), 1);
        assert!(small_strokes[0].1.concentration > body.concentration * 1.5);
    }

    /// The concentration the lines were laid at when they read as felt-tip.
    fn style_conc_of_a_marker() -> f32 {
        Style::new(Seed(7), 0.7, DetailLevel::Large).conc(0.52)
    }

    #[test]
    fn wash_first_lays_the_wash_and_dries_it_before_any_line() {
        let scene = large_icon(DATABASE, &WASH_FIRST);
        let wash = strokes(&scene, PigmentRole::BaseWash);
        let ink = strokes(&scene, PigmentRole::Shadow);
        assert_eq!(wash.len(), 1, "one wash");
        let (wash_tick, wash_stroke) = wash[0];
        let first_line = ink.iter().map(|(t, _)| *t).min().unwrap();
        let dried = scene
            .timeline
            .events
            .iter()
            .find(|e| matches!(e.op, Operation::DryAll))
            .map(|e| e.at_tick)
            .unwrap();
        assert!(
            wash_tick < dried && dried <= first_line,
            "wash {wash_tick}, dry {dried}, first line {first_line}"
        );
        assert!(
            wash_stroke.water > ink[0].1.water,
            "the wash is wetter than the ink"
        );
        let off = large_icon(
            DATABASE,
            &IconHints {
                wash: false,
                ..Default::default()
            },
        );
        assert_eq!(masks(&off), 0);
        assert!(strokes(&off, PigmentRole::BaseWash).is_empty());
        assert_eq!(lines(&off).len(), 3);
    }

    #[test]
    fn ink_first_is_the_default_and_sets_the_lines_before_the_wash_floods_them() {
        assert!(IconHints::default().ink_first);
        assert!(parse_icon_hints("{}").unwrap().ink_first);
        assert_eq!(
            parse_icon_hints(r#"{"inkFirst":false}"#).unwrap(),
            WASH_FIRST
        );
        let scene = large_icon(CPU_BODY, &IconHints::default());
        let ticks = |role| -> Vec<u32> { strokes(&scene, role).iter().map(|(t, _)| *t).collect() };
        let (ink, tint, wash) = (
            ticks(PigmentRole::Shadow),
            ticks(PigmentRole::Accent),
            ticks(PigmentRole::BaseWash),
        );
        assert_eq!((lines(&scene).len(), tint.len(), wash.len()), (3, 1, 1));
        let last_ink = *ink.iter().max().unwrap();
        let dried = scene
            .timeline
            .events
            .iter()
            .find(|e| matches!(e.op, Operation::DryAll))
            .map(|e| e.at_tick)
            .unwrap();
        assert!(last_ink < dried && dried <= tint[0] && tint[0] < wash[0]);
        // Nothing dries the wash before the timeline's own end.
        let dries_after_wash = scene
            .timeline
            .events
            .iter()
            .filter(|e| matches!(e.op, Operation::DryAll) && e.at_tick > wash[0])
            .count();
        assert_eq!(dries_after_wash, 1, "only the closing DryAll");
        // The same marks either way round.
        let wash_first = large_icon(CPU_BODY, &WASH_FIRST);
        let paths = |s: &Scene| -> Vec<Vec<Point>> {
            strokes(s, PigmentRole::Shadow)
                .iter()
                .map(|(_, b)| b.path.clone())
                .collect()
        };
        assert_eq!(paths(&scene), paths(&wash_first));
    }

    #[test]
    fn the_underwash_is_a_loose_seeded_blob_not_a_traced_fill() {
        let elements = parse_icon_elements(DATABASE).unwrap();
        let subpaths: Vec<SubPath> = elements
            .iter()
            .flat_map(|e| e.flatten(FLATTEN_TOLERANCE))
            .map(|mut s| {
                for p in &mut s.points {
                    *p = map_grid(*p);
                }
                s
            })
            .collect();
        let blob = |seed: u64, scale: f32| {
            let style = Style::new(Seed(seed), 0.7, DetailLevel::Large);
            wash_blob(&style, &subpaths, scale).unwrap()
        };
        let a = blob(7, 1.0);
        assert_ne!(a, blob(8, 1.0), "the seed moves the wash");
        assert_eq!(a, blob(7, 1.0), "and the same seed repeats it");
        assert!(
            a.iter()
                .all(|p| (0.0..=1.0).contains(&p.0) && (0.0..=1.0).contains(&p.1))
        );
        // It covers the middle of the icon and stays near its extent.
        assert!(inside(&a, (0.5, 0.5)));
        let hull = convex_hull(
            &subpaths
                .iter()
                .flat_map(|s| s.points.clone())
                .collect::<Vec<_>>(),
        );
        let (blob_area, hull_area) = (polygon_area(&a).abs(), polygon_area(&hull).abs());
        assert!(
            blob_area > hull_area * 0.6 && blob_area < hull_area * 1.15,
            "blob {blob_area} vs hull {hull_area}"
        );
        // Loose: it does not sit on the outline all the way round.
        let missed = hull.iter().filter(|&&p| !inside(&a, p)).count();
        assert!(missed > 0, "the wash falls short of the lines somewhere");
        assert!(polygon_area(&blob(7, 0.5)).abs() < blob_area * 0.3);
        assert!(wash_blob(&Style::new(Seed(7), 0.7, DetailLevel::Large), &[], 1.0).is_none());
    }

    #[test]
    fn the_wash_keeps_to_the_silhouette_of_a_concave_icon() {
        // A flag: the pennant encloses paper, the pole below it does not.
        let flag = r#"[["path",{"d":"M4 22V4a1 1 0 0 1 .4-.8A6 6 0 0 1 8 2c3 0 5 2 7.333 2q2 0 3.067-.8A1 1 0 0 1 20 4v10a1 1 0 0 1-.4.8A6 6 0 0 1 16 16c-3 0-5-2-8-2a6 6 0 0 0-4 1.528"}]]"#;
        let elements = parse_icon_elements(flag).unwrap();
        let subpaths: Vec<SubPath> = elements
            .iter()
            .flat_map(|e| e.flatten(FLATTEN_TOLERANCE))
            .map(|mut s| {
                for p in &mut s.points {
                    *p = map_grid(*p);
                }
                s
            })
            .collect();
        for seed in [1, 7, 42] {
            let style = Style::new(Seed(seed), 0.7, DetailLevel::Large);
            let tight = wash_blob(&style, &subpaths, 1.0).unwrap();
            let hull = hull_blob(&style, &subpaths, 1.0).unwrap();
            assert!(inside(&tight, map_grid((12.0, 9.0))), "the pennant");
            for y in [19.0, 21.0] {
                assert!(!inside(&tight, map_grid((4.0, y))), "the pole at {y}");
                assert!(!inside(&tight, map_grid((12.0, y))), "the air at {y}");
            }
            assert!(
                inside(&hull, map_grid((8.0, 17.5))),
                "the hull washes the air beside the pole"
            );
            assert!(polygon_area(&tight).abs() < polygon_area(&hull).abs());
        }
    }

    #[test]
    fn a_single_line_still_gets_a_pool_of_wash() {
        let scene = large_icon(r#"[["path",{"d":"M5 12h14"}]]"#, &IconHints::default());
        assert_eq!(scene.validate(), Ok(()));
        assert_eq!(masks(&scene), 1);
        let Some(Operation::SetMask(mask)) = scene
            .timeline
            .events
            .iter()
            .map(|e| &e.op)
            .find(|op| matches!(op, Operation::SetMask(_)))
        else {
            unreachable!()
        };
        let (y0, y1) = mask
            .points()
            .iter()
            .fold((f32::MAX, f32::MIN), |(lo, hi), p| {
                (lo.min(p.y), hi.max(p.y))
            });
        assert!(y1 - y0 > WASH_MIN_RADIUS, "the blob has height: {y0}..{y1}");
    }

    #[test]
    fn an_enclosed_small_shape_takes_the_second_tint() {
        let scene = large_icon(CPU_BODY, &IconHints::default());
        assert_eq!(masks(&scene), 2, "the wash and the core");
        assert_eq!(strokes(&scene, PigmentRole::Accent).len(), 1);
        assert_eq!(lines(&scene).len(), 3, "the core keeps its outline");
        let untinted = large_icon(
            CPU_BODY,
            &IconHints {
                tint: false,
                ..Default::default()
            },
        );
        assert_eq!(masks(&untinted), 1);
        assert!(strokes(&untinted, PigmentRole::Accent).is_empty());
        let glow = large_icon(
            CPU_BODY,
            &IconHints {
                tint_role: PigmentRole::Glow,
                ..Default::default()
            },
        );
        assert_eq!(strokes(&glow, PigmentRole::Glow).len(), 1);
        // A closed shape with nothing around it states no solidity.
        assert!(
            strokes(
                &large_icon(DATABASE, &IconHints::default()),
                PigmentRole::Accent
            )
            .is_empty()
        );
    }

    #[test]
    fn fill_tints_the_named_subpaths_and_nothing_else() {
        let plain = large_icon(DATABASE, &IconHints::default());
        let hinted = large_icon(
            DATABASE,
            &IconHints {
                fill: vec![1, 99],
                ..Default::default()
            },
        );
        assert_eq!(masks(&plain), 1, "the wash only");
        assert_eq!(masks(&hinted), 2, "the wash plus the closed-up sides");
        assert_eq!(strokes(&hinted, PigmentRole::Accent).len(), 1);
        assert_eq!(
            lines(&hinted).len(),
            3,
            "a tinted subpath is still drawn as a line"
        );
    }

    #[test]
    fn holes_lift_out_of_the_wet_wash() {
        let json = r#"[["circle",{"cx":"7.5","cy":"15.5","r":"5.5"}]]"#;
        for ink_first in [true, false] {
            let scene = large_icon(
                json,
                &IconHints {
                    holes: vec![(7.5, 15.5, 2.2)],
                    ink_first,
                    ..Default::default()
                },
            );
            let events = &scene.timeline.events;
            let tick_of = |op: fn(&Operation) -> bool| {
                events
                    .iter()
                    .find(|e| op(&e.op))
                    .map(|e| e.at_tick)
                    .unwrap()
            };
            let mask_tick = tick_of(|op| matches!(op, Operation::SetMask(_)));
            let lift_tick = tick_of(|op| matches!(op, Operation::Lift(_)));
            // What ends the wash's time wet: the `DryAll` before the lines
            // wash-first, the timeline's own ink-first.
            let dried = events
                .iter()
                .filter(|e| matches!(e.op, Operation::DryAll))
                .map(|e| e.at_tick)
                .find(|&t| t > mask_tick)
                .unwrap();
            assert!(
                mask_tick < lift_tick && lift_tick < dried,
                "ink_first {ink_first}: lift at {lift_tick}, wash laid at {mask_tick}, dry at {dried}"
            );
        }
    }

    #[test]
    fn every_test_set_icon_builds_a_valid_scene() {
        let json = std::fs::read_to_string(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/tests/fixtures/lucide-icons.json"
        ))
        .expect("tests/fixtures/lucide-icons.json");
        let data: serde_json::Map<String, serde_json::Value> =
            serde_json::from_str(&json).expect("icon map");
        let palette = Palette::moonlight();
        for (name, elements) in &data {
            let elements = parse_icon_elements(&elements.to_string()).unwrap_or_else(|e| {
                panic!("{name}: {e}");
            });
            for detail in DetailLevel::ALL {
                let scene = svg_icon_scene(
                    name,
                    &elements,
                    Seed(7),
                    &palette,
                    0.7,
                    detail,
                    Background::Transparent,
                    None,
                    &IconHints::default(),
                );
                assert_eq!(scene.validate(), Ok(()), "{name} / {detail:?}");
                assert!(
                    scene.id.0.starts_with("lucide-"),
                    "{name} id: {}",
                    scene.id.0
                );
            }
        }
    }
}
