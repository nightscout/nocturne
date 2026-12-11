//! The face's rows, fitted to the unobstructed bounds: Timeline Quick View takes the graph, then
//! the footer, and never covers the reading. A round screen pulls the rows in from its cut-off
//! corners.

use crate::geometry::Rect;

/// The graph is left out below this height.
pub const GRAPH_MIN_HEIGHT: i16 = 20;

/// Sizes that follow the screen: Pebble Time 2 and Round 2 (200 px wide or more) get the larger
/// fonts.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Metrics {
    pub large: bool,
    pub time_h: i16,
    pub value_h: i16,
    pub small_h: i16,
    pub code_h: i16,
    /// Side of one trend arrow's square.
    pub arrow: i16,
    pub stroke: u8,
    pub pad: i16,
}

impl Metrics {
    #[must_use]
    pub const fn for_width(width: i16) -> Self {
        let large = width >= 200;
        Self {
            large,
            time_h: if large { 50 } else { 40 },
            value_h: 50,
            small_h: if large { 28 } else { 22 },
            code_h: 34,
            arrow: if large { 28 } else { 24 },
            stroke: if large { 4 } else { 3 },
            pad: if large { 4 } else { 2 },
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Layout {
    pub metrics: Metrics,
    pub time: Rect,
    /// Everything between the time and the footer: the reading, or a sign-in or waiting message.
    pub body: Rect,
    pub value: Rect,
    pub detail: Rect,
    pub graph: Option<Rect>,
    /// Left out when it would overlap the reading's detail line.
    pub footer: Option<Rect>,
}

#[must_use]
pub fn layout(bounds: Rect, round: bool) -> Layout {
    let m = Metrics::for_width(bounds.w);
    let inset_y = if round { bounds.h / 10 } else { 0 };
    let inset_x = if round { bounds.w / 8 } else { m.pad * 2 };
    let left = bounds.x + inset_x;
    let width = bounds.w - inset_x * 2;
    let top = bounds.y + inset_y;
    let bottom = bounds.bottom() - inset_y;

    // LECO's line box has blank space above the digits: lift the time so it sits near the top.
    let lift = if m.large { 4 } else { 6 };
    let time = Rect::new(bounds.x, top - lift, bounds.w, m.time_h);
    let body_top = top + m.time_h;
    let value = Rect::new(left, body_top, width, m.value_h);
    let detail = Rect::new(left, value.bottom() - 4, width, m.small_h);

    let footer_y = bottom - m.small_h;
    let footer = (footer_y >= detail.bottom()).then(|| Rect::new(left, footer_y, width, m.small_h));
    let body_bottom = footer.map_or(bottom, |f| f.y);
    let body = Rect::new(left, body_top, width, body_bottom - body_top);

    let graph_top = detail.bottom() + m.pad;
    let graph_h = body_bottom - graph_top - m.pad * 2;
    let graph = (graph_h >= GRAPH_MIN_HEIGHT).then(|| Rect::new(left, graph_top, width, graph_h));

    Layout {
        metrics: m,
        time,
        body,
        value,
        detail,
        graph,
        footer,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pebble_time_2_has_room_for_the_graph() {
        let l = layout(Rect::new(0, 0, 200, 228), false);
        assert!(l.metrics.large);
        let graph = l.graph.unwrap_or_default();
        let footer = l.footer.unwrap_or_default();
        assert!(graph.h >= 50, "graph height {}", graph.h);
        assert!(graph.bottom() <= footer.y);
        assert_eq!(footer.bottom(), 228);
    }

    #[test]
    fn the_older_rectangular_watches_keep_a_graph() {
        let l = layout(Rect::new(0, 0, 144, 168), false);
        assert!(!l.metrics.large);
        assert!(l.graph.is_some());
        assert!(l.footer.is_some());
    }

    #[test]
    fn quick_view_drops_the_graph_and_footer_before_the_reading() {
        let l = layout(Rect::new(0, 0, 144, 168 - 51), false);
        assert!(l.graph.is_none());
        assert!(l.footer.is_none());
        assert!(l.detail.bottom() <= 168 - 51);
    }

    #[test]
    fn quick_view_on_pebble_time_2_keeps_the_footer() {
        let l = layout(Rect::new(0, 0, 200, 228 - 51), false);
        let footer = l.footer.unwrap_or_default();
        assert!(l.detail.bottom() <= footer.y);
    }

    #[test]
    fn a_round_screen_insets_the_rows() {
        let l = layout(Rect::new(0, 0, 180, 180), true);
        let footer = l.footer.unwrap_or_default();
        assert!(footer.x >= 180 / 8);
        assert!(footer.bottom() <= 180 - 18);
    }
}
