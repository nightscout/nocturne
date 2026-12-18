//! Places the three-hour graph's dots and target band in a rectangle.

use crate::geometry::{Point, Rect, to_i16};
use crate::state::{GRAPH_SLOTS, Graph};

/// The bottom of the scale, mg/dL.
pub const FLOOR_MGDL: i32 = 40;
/// The top of the scale unless a reading is higher, mg/dL.
pub const MIN_TOP_MGDL: i32 = 300;
/// One graph slot.
pub const SLOT_SECONDS: i64 = 5 * 60;

/// A graph fitted to a rectangle.
pub struct Plot<'a> {
    graph: &'a Graph,
    rect: Rect,
    top: i32,
    newest: usize,
    /// Slots the graph has aged since `end_time`: the right edge is now, not the last reading.
    shift: usize,
}

impl<'a> Plot<'a> {
    /// None when the graph has no readings, or all of them have aged off its left edge.
    #[must_use]
    pub fn new(graph: &'a Graph, rect: Rect, now: i64) -> Option<Self> {
        let newest = graph.values.iter().rposition(|&v| v != 0)?;
        let aged = if graph.end_time == 0 {
            0
        } else {
            now.saturating_sub(i64::from(graph.end_time)).max(0) / SLOT_SECONDS
        };
        let shift = usize::try_from(aged)
            .unwrap_or(GRAPH_SLOTS)
            .min(GRAPH_SLOTS);
        if newest < shift {
            return None;
        }
        let highest = graph
            .values
            .get(shift..)
            .unwrap_or_default()
            .iter()
            .map(|&v| i32::from(v) * 2)
            .max()
            .unwrap_or(0);
        // Round a higher top up to the next 50 mg/dL so the scale moves in steps, not per reading.
        let top = if highest > MIN_TOP_MGDL {
            (highest + 49) / 50 * 50
        } else {
            MIN_TOP_MGDL
        };
        Some(Self {
            graph,
            rect,
            top,
            newest,
            shift,
        })
    }

    #[must_use]
    pub fn y(&self, mgdl: i32) -> i16 {
        let clamped = mgdl.clamp(FLOOR_MGDL, self.top);
        let span = i32::from(self.rect.h).saturating_sub(1).max(0);
        let offset = (clamped - FLOOR_MGDL) * span / (self.top - FLOOR_MGDL);
        to_i16(i32::from(self.rect.bottom()) - 1 - offset)
    }

    fn x(&self, slot: usize) -> i16 {
        let span = i32::from(self.rect.w).saturating_sub(1).max(0);
        let slot = i32::try_from(slot).unwrap_or(0);
        let last = i32::try_from(GRAPH_SLOTS - 1).unwrap_or(1);
        to_i16(i32::from(self.rect.x) + slot * span / last)
    }

    /// The dot for `slot`, or None when the slot has no reading or has aged off the graph.
    #[must_use]
    pub fn point(&self, slot: usize) -> Option<Point> {
        let value = *self.graph.values.get(slot).filter(|&&v| v != 0)?;
        let shown = slot.checked_sub(self.shift)?;
        Some(Point::new(self.x(shown), self.y(i32::from(value) * 2)))
    }

    /// The slot of the newest reading.
    #[must_use]
    pub const fn newest(&self) -> usize {
        self.newest
    }

    /// The target band's top and bottom y, when the phone sent a range.
    #[must_use]
    pub fn range(&self) -> Option<(i16, i16)> {
        let (low, high) = (self.graph.range_low, self.graph.range_high);
        (low != 0 && high > low).then(|| (self.y(i32::from(high)), self.y(i32::from(low))))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn graph_with(values: &[(usize, u8)]) -> Graph {
        let mut graph = Graph::new();
        for &(slot, value) in values {
            if let Some(v) = graph.values.get_mut(slot) {
                *v = value;
            }
        }
        graph
    }

    #[test]
    fn an_empty_graph_has_no_plot() {
        assert!(Plot::new(&Graph::new(), Rect::new(0, 0, 100, 50), 0).is_none());
    }

    #[test]
    fn the_scale_runs_from_the_floor_at_the_bottom_to_the_top() {
        let graph = graph_with(&[(0, 20), (35, 150)]);
        let plot = Plot::new(&graph, Rect::new(0, 10, 100, 51), 0);
        let plot = plot.as_ref();
        assert_eq!(plot.map(|p| p.y(FLOOR_MGDL)), Some(60));
        assert_eq!(plot.map(|p| p.y(MIN_TOP_MGDL)), Some(10));
        assert_eq!(
            plot.and_then(|p| p.point(0)),
            Some(Point::new(0, 60)),
            "below the floor sits on it"
        );
        assert_eq!(
            plot.and_then(|p| p.point(35)),
            Some(Point::new(99, 10)),
            "the last slot is the right edge"
        );
        assert_eq!(plot.map(Plot::newest), Some(35));
    }

    #[test]
    fn a_reading_above_the_default_top_raises_it_in_steps() {
        let graph = graph_with(&[(35, 170)]); // 340 mg/dL
        let plot = Plot::new(&graph, Rect::new(0, 0, 10, 101), 0);
        assert_eq!(plot.map(|p| p.y(350)), Some(0));
    }

    #[test]
    fn the_band_needs_both_bounds() {
        let mut graph = graph_with(&[(35, 60)]);
        graph.range_low = 70;
        assert!(
            Plot::new(&graph, Rect::new(0, 0, 10, 10), 0)
                .and_then(|p| p.range())
                .is_none()
        );
        graph.range_high = 180;
        let band = Plot::new(&graph, Rect::new(0, 0, 10, 261), 0).and_then(|p| p.range());
        assert_eq!(band, Some((120, 230)));
    }

    #[test]
    fn the_graph_ages_toward_its_left_edge() {
        let mut graph = graph_with(&[(0, 60), (35, 60)]);
        graph.end_time = 10_000;
        let rect = Rect::new(0, 0, 36, 50);

        let fresh = Plot::new(&graph, rect, 10_000 + SLOT_SECONDS - 1);
        assert_eq!(
            fresh.as_ref().and_then(|p| p.point(35)).map(|p| p.x),
            Some(35)
        );

        let aged = Plot::new(&graph, rect, 10_000 + 4 * SLOT_SECONDS);
        let aged = aged.as_ref();
        assert_eq!(
            aged.and_then(|p| p.point(35)).map(|p| p.x),
            Some(31),
            "20 minutes old: the last reading sits four slots from now"
        );
        assert_eq!(
            aged.and_then(|p| p.point(0)),
            None,
            "the oldest slot has aged off"
        );
    }

    #[test]
    fn a_high_that_has_aged_off_no_longer_sets_the_scale() {
        let mut graph = graph_with(&[(0, 200), (35, 60)]);
        graph.end_time = 10_000;
        let rect = Rect::new(0, 0, 10, 101);
        let fresh = Plot::new(&graph, rect, 10_000);
        let aged = Plot::new(&graph, rect, 10_000 + SLOT_SECONDS);
        assert_eq!(
            fresh.map(|p| p.y(400)),
            Some(0),
            "400 mg/dL is the top while it is drawn"
        );
        assert_eq!(aged.map(|p| p.y(MIN_TOP_MGDL)), Some(0));
    }

    #[test]
    fn a_graph_older_than_its_window_has_no_plot() {
        let mut graph = graph_with(&[(35, 60)]);
        graph.end_time = 10_000;
        let window = i64::try_from(GRAPH_SLOTS).unwrap_or(0) * SLOT_SECONDS;
        assert!(Plot::new(&graph, Rect::new(0, 0, 36, 50), 10_000 + window).is_none());
    }
}
