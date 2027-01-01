//! Draws the face from the state, with the layout and decisions of `nocturne_pebble_core`.

use core::ffi::{CStr, c_char};
use core::ptr;

use nocturne_pebble_core::face::{self, Body, Footer, FooterLeft};
use nocturne_pebble_core::format;
use nocturne_pebble_core::geometry::{Point, Rect};
use nocturne_pebble_core::graph::Plot;
use nocturne_pebble_core::layout::{self, Layout, Metrics};
use nocturne_pebble_core::state::{AlertLevel, Band, GlucoseState, ShownAlert, Trend};
use nocturne_pebble_core::text::Text;
use nocturne_pebble_core::trend;

use crate::ffi::{
    self, Color, GContext, GCornerMask, GFont, GPoint, GRect, GSize, GTextAlignment,
    GTextOverflowMode, SystemFont,
};

const ROUND: bool = cfg!(feature = "round");

/// A drawing context the SDK handed to a layer's update proc.
pub(crate) struct Canvas {
    ctx: *mut GContext,
}

impl Canvas {
    /// # Safety
    /// `ctx` is the context passed to the running update proc, and the canvas does not outlive it.
    pub(crate) const unsafe fn new(ctx: *mut GContext) -> Self {
        Self { ctx }
    }

    fn fill_rect(&self, rect: Rect, radius: u16, color: Color) {
        let corners = if radius == 0 {
            GCornerMask::None
        } else {
            GCornerMask::All
        };
        // SAFETY: `ctx` is valid for this draw (see `new`).
        unsafe {
            ffi::graphics_context_set_fill_color(self.ctx, color.gcolor());
            ffi::graphics_fill_rect(self.ctx, grect(rect), radius, corners);
        }
    }

    fn fill_circle(&self, center: Point, radius: u16, color: Color) {
        // SAFETY: `ctx` is valid for this draw (see `new`).
        unsafe {
            ffi::graphics_context_set_fill_color(self.ctx, color.gcolor());
            ffi::graphics_fill_circle(self.ctx, gpoint(center), radius);
        }
    }

    fn stroke(&self, color: Color, width: u8) {
        // SAFETY: `ctx` is valid for this draw (see `new`).
        unsafe {
            ffi::graphics_context_set_stroke_color(self.ctx, color.gcolor());
            ffi::graphics_context_set_stroke_width(self.ctx, width);
            ffi::graphics_context_set_antialiased(self.ctx, true);
        }
    }

    fn line(&self, from: Point, to: Point) {
        // SAFETY: `ctx` is valid for this draw (see `new`).
        unsafe { ffi::graphics_draw_line(self.ctx, gpoint(from), gpoint(to)) }
    }

    #[cfg(not(feature = "color"))]
    fn pixel(&self, at: Point) {
        // SAFETY: `ctx` is valid for this draw (see `new`).
        unsafe { ffi::graphics_draw_pixel(self.ctx, gpoint(at)) }
    }

    fn text(
        &self,
        text: &CStr,
        font: GFont,
        rect: Rect,
        overflow: GTextOverflowMode,
        align: GTextAlignment,
        color: Color,
    ) {
        // SAFETY: `ctx` is valid for this draw (see `new`); `text` is NUL-terminated; a null
        // attributes pointer means none.
        unsafe {
            ffi::graphics_context_set_text_color(self.ctx, color.gcolor());
            ffi::graphics_draw_text(
                self.ctx,
                text.as_ptr(),
                font,
                grect(rect),
                overflow,
                align,
                ptr::null_mut(),
            );
        }
    }
}

fn text_size(
    text: &CStr,
    font: GFont,
    rect: Rect,
    overflow: GTextOverflowMode,
    align: GTextAlignment,
) -> GSize {
    // SAFETY: `text` is NUL-terminated and `font` came from `fonts_get_system_font`.
    unsafe {
        ffi::graphics_text_layout_get_content_size(
            text.as_ptr(),
            font,
            grect(rect),
            overflow,
            align,
        )
    }
}

const fn grect(r: Rect) -> GRect {
    GRect {
        origin: ffi::GPoint { x: r.x, y: r.y },
        size: GSize { w: r.w, h: r.h },
    }
}

const fn gpoint(p: Point) -> GPoint {
    GPoint { x: p.x, y: p.y }
}

struct Fonts {
    time: GFont,
    value: GFont,
    small: GFont,
    small_bold: GFont,
    code: GFont,
}

impl Fonts {
    /// The bold small font, or the regular one when the bold does not fit `row`'s width.
    fn fitting(&self, text: &CStr, row: Rect) -> GFont {
        let wider = Rect::new(row.x, row.y, row.w.saturating_mul(2), row.h);
        let width = text_size(
            text,
            self.small_bold,
            wider,
            GTextOverflowMode::TrailingEllipsis,
            GTextAlignment::Left,
        )
        .w;
        if width > row.w {
            self.small
        } else {
            self.small_bold
        }
    }

    fn for_metrics(m: &Metrics) -> Self {
        let (time, small, small_bold) = if m.large {
            (
                SystemFont::Leco42Numbers,
                SystemFont::Gothic24,
                SystemFont::Gothic24Bold,
            )
        } else {
            (
                SystemFont::Leco32BoldNumbers,
                SystemFont::Gothic18,
                SystemFont::Gothic18Bold,
            )
        };
        Self {
            time: time.load(),
            value: SystemFont::Bitham42Bold.load(),
            small: small.load(),
            small_bold: small_bold.load(),
            code: SystemFont::Gothic28Bold.load(),
        }
    }
}

// --- Colour: the nearest of Pebble's 64 colours to the web app's glucose tokens
// (--glucose-very-low and the rest). Black-and-white watches draw white on black, and urgency
// rides on the boxed value and the band's word instead.

const fn band_color(band: Band) -> Color {
    if cfg!(feature = "color") {
        match band {
            Band::UrgentLow => Color::Red,
            Band::Low => Color::Orange,
            Band::InRange => Color::TiffanyBlue,
            Band::High => Color::PictonBlue,
            Band::UrgentHigh => Color::JazzberryJam,
            Band::Unknown => Color::White,
        }
    } else {
        Color::White
    }
}

/// Text on a filled band colour.
const fn band_ink(band: Band) -> Color {
    if cfg!(feature = "color") && !matches!(band, Band::UrgentLow | Band::UrgentHigh) {
        Color::Black
    } else if cfg!(feature = "color") {
        Color::White
    } else {
        Color::Black
    }
}

const fn muted() -> Color {
    if cfg!(feature = "color") {
        Color::DarkGray
    } else {
        Color::White
    }
}

const fn secondary() -> Color {
    if cfg!(feature = "color") {
        Color::LightGray
    } else {
        Color::White
    }
}

const fn alert_color(level: AlertLevel) -> Color {
    if !cfg!(feature = "color") {
        return Color::White;
    }
    match level {
        AlertLevel::Urgent => Color::Red,
        AlertLevel::Warning => Color::Orange,
        AlertLevel::Info | AlertLevel::None => Color::DarkGray,
    }
}

const fn alert_ink(level: AlertLevel) -> Color {
    if cfg!(feature = "color") && !matches!(level, AlertLevel::Warning) {
        Color::White
    } else {
        Color::Black
    }
}

// --- The face ----------------------------------------------------------------------------------
//
// Each section draws in a frame of its own (`#[inline(never)]`), so the face needs the deepest
// section's stack rather than the sum of them: see `init` in lib.rs.

pub(crate) fn draw(
    canvas: &Canvas,
    bounds: Rect,
    now: i64,
    phone_connected: bool,
    state: &GlucoseState,
) {
    let layout = layout::layout(bounds, ROUND);
    let fonts = Fonts::for_metrics(&layout.metrics);
    canvas.fill_rect(bounds, 0, Color::Black);

    draw_time(canvas, &fonts, layout.time, now);
    let stale = state.is_stale(now);

    match face::body(state, now, phone_connected) {
        Body::SignIn { url, code } => draw_sign_in(canvas, &fonts, &layout, url, code),
        Body::Waiting(waiting) => draw_waiting(canvas, &fonts, layout.body, waiting.text()),
        Body::Reading => draw_reading(canvas, &fonts, &layout, state, stale, now),
    }

    if let Some(row) = layout.footer {
        draw_footer(
            canvas,
            &fonts,
            &layout.metrics,
            row,
            face::footer(state, now, phone_connected),
        );
    }
}

#[inline(never)]
fn draw_time(canvas: &Canvas, fonts: &Fonts, row: Rect, now: i64) {
    let mut buffer = [0u8; 8];
    let format = if ffi::clock_is_24h_style() {
        c"%H:%M"
    } else {
        c"%I:%M"
    };
    let seconds = ffi::time_t::try_from(now).unwrap_or_default();
    // SAFETY: `localtime` reads the time and returns the SDK's static `tm`; `strftime` writes at most
    // `buffer.len()` bytes, NUL included, and both pointers are valid for the call.
    let written = unsafe {
        let tm = ffi::localtime(&raw const seconds);
        ffi::strftime(
            buffer.as_mut_ptr().cast::<c_char>(),
            buffer.len(),
            format.as_ptr(),
            tm,
        )
    };
    let text = Text::<8>::from_bytes(buffer.get(..written).unwrap_or_default());
    // A 12-hour clock drops the leading zero.
    let shown = match text.as_bytes() {
        [b'0', rest @ ..] if !ffi::clock_is_24h_style() => Text::<8>::from_bytes(rest),
        _ => text,
    };
    canvas.text(
        shown.as_c_str(),
        fonts.time,
        row,
        GTextOverflowMode::Fill,
        GTextAlignment::Center,
        Color::White,
    );
}

#[inline(never)]
fn draw_reading(
    canvas: &Canvas,
    fonts: &Fonts,
    layout: &Layout,
    state: &GlucoseState,
    stale: bool,
    now: i64,
) {
    draw_value(canvas, fonts, &layout.metrics, layout.value, state, stale);

    let detail = format::detail_line(&state.reading, stale, state.age_seconds(now));
    canvas.text(
        detail.as_c_str(),
        fonts.small_bold,
        layout.detail,
        GTextOverflowMode::TrailingEllipsis,
        GTextAlignment::Center,
        Color::White,
    );

    if let Some(plot) = layout
        .graph
        .and_then(|rect| Plot::new(&state.graph, rect, now).map(|plot| (plot, rect)))
    {
        draw_graph(
            canvas,
            &layout.metrics,
            &plot.0,
            plot.1,
            state.reading.band,
            stale,
        );
    }
}

fn draw_value(
    canvas: &Canvas,
    fonts: &Fonts,
    m: &Metrics,
    row: Rect,
    state: &GlucoseState,
    stale: bool,
) {
    let reading = &state.reading;
    let shown_trend = if stale { Trend::None } else { reading.trend };
    let boxed = !stale && reading.band.is_out_of_range();

    let measure = Rect::new(0, 0, row.w, m.value_h);
    let size = text_size(
        reading.value.as_c_str(),
        fonts.value,
        measure,
        GTextOverflowMode::Fill,
        GTextAlignment::Left,
    );
    let arrows_w = trend::width(shown_trend, m.arrow);
    let gap = if arrows_w == 0 { 0 } else { m.pad * 2 };
    let x = row.x + (row.w - (size.w + gap + arrows_w)) / 2;

    // Bitham's line box has blank space above the digits; the ink sits in its lower part.
    let value_box = Rect::new(x, row.y - 6, size.w + 2, m.value_h);
    let ink = Rect::new(x - m.pad * 2, row.y + 4, size.w + m.pad * 4, m.value_h - 8);

    let color = if stale {
        muted()
    } else if boxed {
        canvas.fill_rect(ink, 6, band_color(reading.band));
        band_ink(reading.band)
    } else {
        band_color(reading.band)
    };
    canvas.text(
        reading.value.as_c_str(),
        fonts.value,
        value_box,
        GTextOverflowMode::Fill,
        GTextAlignment::Left,
        color,
    );

    if stale {
        // A struck-through value cannot pass for a live one, in colour or in black and white.
        canvas.stroke(Color::White, m.stroke);
        let mid = ink.center_y();
        canvas.line(
            Point::new(x - m.pad, mid),
            Point::new(x + size.w + m.pad, mid),
        );
    }

    let arrows = trend::arrows(shown_trend, x + size.w + gap, ink.center_y(), m.arrow);
    canvas.stroke(
        if boxed {
            band_color(reading.band)
        } else {
            Color::White
        },
        m.stroke,
    );
    for arrow in arrows.segments.iter().take(arrows.count) {
        for segment in arrow {
            canvas.line(segment.from, segment.to);
        }
    }
}

fn draw_graph(canvas: &Canvas, m: &Metrics, plot: &Plot<'_>, rect: Rect, band: Band, stale: bool) {
    if let Some((top, bottom)) = plot.range() {
        if cfg!(feature = "color") {
            canvas.fill_rect(
                Rect::new(rect.x, top, rect.w, bottom - top + 1),
                0,
                Color::MidnightGreen,
            );
        } else {
            draw_dotted_bounds(canvas, rect, top, bottom);
        }
    }

    let radius: u16 = if m.large { 2 } else { 1 };
    let newest = plot.newest();
    for slot in (0..newest).filter_map(|slot| plot.point(slot)) {
        canvas.fill_circle(slot, radius, Color::White);
    }
    if let Some(point) = plot.point(newest) {
        canvas.fill_circle(
            point,
            radius + 2,
            if stale { muted() } else { band_color(band) },
        );
    }
}

#[cfg(not(feature = "color"))]
fn draw_dotted_bounds(canvas: &Canvas, rect: Rect, top: i16, bottom: i16) {
    canvas.stroke(Color::White, 1);
    for x in (rect.x..rect.x.saturating_add(rect.w)).step_by(3) {
        canvas.pixel(Point::new(x, top));
        canvas.pixel(Point::new(x, bottom));
    }
}

#[cfg(feature = "color")]
fn draw_dotted_bounds(_canvas: &Canvas, _rect: Rect, _top: i16, _bottom: i16) {}

#[inline(never)]
fn draw_sign_in(canvas: &Canvas, fonts: &Fonts, layout: &Layout, url: &Text<96>, code: &Text<16>) {
    let m = &layout.metrics;
    let area = layout.body;
    let mut y = area.y;
    canvas.text(
        c"To sign in, go to",
        fonts.small,
        Rect::new(area.x, y, area.w, m.small_h),
        GTextOverflowMode::TrailingEllipsis,
        GTextAlignment::Center,
        Color::White,
    );
    y += m.small_h;
    let (host, path) = face::address_lines(url);
    for line in [host.as_c_str(), path] {
        let row = Rect::new(area.x, y, area.w, m.small_h);
        canvas.text(
            line,
            fonts.fitting(line, row),
            row,
            GTextOverflowMode::TrailingEllipsis,
            GTextAlignment::Center,
            Color::White,
        );
        y += m.small_h;
    }
    canvas.text(
        code.as_c_str(),
        fonts.code,
        Rect::new(area.x, y, area.w, m.code_h),
        GTextOverflowMode::Fill,
        GTextAlignment::Center,
        band_color(Band::InRange),
    );
}

#[inline(never)]
fn draw_waiting(canvas: &Canvas, fonts: &Fonts, area: Rect, text: &CStr) {
    let size = text_size(
        text,
        fonts.small_bold,
        area,
        GTextOverflowMode::WordWrap,
        GTextAlignment::Center,
    );
    let rect = Rect::new(area.x, area.y + (area.h - size.h) / 2, area.w, size.h + 4);
    canvas.text(
        text,
        fonts.small_bold,
        rect,
        GTextOverflowMode::WordWrap,
        GTextAlignment::Center,
        Color::White,
    );
}

#[inline(never)]
fn draw_footer(canvas: &Canvas, fonts: &Fonts, metrics: &Metrics, row: Rect, footer: Footer<'_>) {
    let pad = metrics.pad;
    match footer {
        Footer::Alert(ShownAlert {
            level,
            text,
            is_last_known,
        }) => {
            let mut shown = Text::<56>::new();
            if is_last_known {
                shown.push(b"Last: ");
            }
            shown.push(text.as_bytes());
            canvas.fill_rect(row, 4, alert_color(level));
            let inner = Rect::new(row.x + pad, row.y - 2, row.w - pad * 2, row.h);
            canvas.text(
                shown.as_c_str(),
                fonts.small_bold,
                inner,
                GTextOverflowMode::TrailingEllipsis,
                GTextAlignment::Center,
                alert_ink(level),
            );
        }
        Footer::Line { left, right } => {
            let date = date_text();
            let (left_text, left_color) = match left {
                FooterLeft::NoPhone => (c"No phone", Color::White),
                FooterLeft::ClockBehind => (c"Watch clock is behind", Color::White),
                FooterLeft::AlertsNotWorking => (c"Alerts not working", Color::White),
                FooterLeft::Notice(notice) => (notice.as_c_str(), Color::White),
                FooterLeft::Date => (date.as_c_str(), secondary()),
            };
            match right {
                Some(right) if !ROUND && fits_beside(fonts, row, pad, left_text, right) => {
                    let right_w = text_size(
                        right.as_c_str(),
                        fonts.small,
                        row,
                        GTextOverflowMode::Fill,
                        GTextAlignment::Right,
                    )
                    .w;
                    let left_row = Rect::new(row.x, row.y, row.w - right_w - pad * 2, row.h);
                    canvas.text(
                        left_text,
                        fonts.small,
                        left_row,
                        GTextOverflowMode::TrailingEllipsis,
                        GTextAlignment::Left,
                        left_color,
                    );
                    canvas.text(
                        right.as_c_str(),
                        fonts.small,
                        row,
                        GTextOverflowMode::Fill,
                        GTextAlignment::Right,
                        Color::White,
                    );
                }
                // Without room for both (a round screen, or a narrow one), IOB and COB take the
                // row from the date.
                Some(right) => {
                    canvas.text(
                        right.as_c_str(),
                        fonts.small,
                        row,
                        GTextOverflowMode::TrailingEllipsis,
                        GTextAlignment::Center,
                        Color::White,
                    );
                }
                None => {
                    canvas.text(
                        left_text,
                        fonts.small,
                        row,
                        GTextOverflowMode::TrailingEllipsis,
                        GTextAlignment::Center,
                        left_color,
                    );
                }
            }
        }
    }
}

/// Whether `left` and `right` fit on `row` side by side, `pad` twice between them.
fn fits_beside(fonts: &Fonts, row: Rect, pad: i16, left: &CStr, right: &Text<28>) -> bool {
    let wider = Rect::new(row.x, row.y, row.w.saturating_mul(2), row.h);
    let width = |text: &CStr| {
        text_size(
            text,
            fonts.small,
            wider,
            GTextOverflowMode::TrailingEllipsis,
            GTextAlignment::Left,
        )
        .w
    };
    width(left) + pad * 2 + width(right.as_c_str()) <= row.w
}

fn date_text() -> Text<16> {
    let mut buffer = [0u8; 16];
    // SAFETY: as in `draw_time`.
    let written = unsafe {
        let seconds = ffi::time(ptr::null_mut());
        let tm = ffi::localtime(&raw const seconds);
        ffi::strftime(
            buffer.as_mut_ptr().cast::<c_char>(),
            buffer.len(),
            c"%a %d".as_ptr(),
            tm,
        )
    };
    Text::from_bytes(buffer.get(..written).unwrap_or_default())
}
