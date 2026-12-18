//! The trend arrows beside the value, as line segments: one to three arrows, each a shaft and two
//! wings.

use crate::geometry::{Point, to_i16};
use crate::state::Trend;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Segment {
    pub from: Point,
    pub to: Point,
}

/// The segments of up to three arrows; `count` arrows are filled.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Arrows {
    pub segments: [[Segment; 3]; 3],
    pub count: usize,
}

/// Direction in thousandths (a diagonal scaled by 1/sqrt 2) and how many arrows.
const fn spec(trend: Trend) -> (i32, i32, usize) {
    match trend {
        Trend::TripleUp => (0, -1000, 3),
        Trend::DoubleUp => (0, -1000, 2),
        Trend::SingleUp => (0, -1000, 1),
        Trend::FortyFiveUp => (707, -707, 1),
        Trend::Flat => (1000, 0, 1),
        Trend::FortyFiveDown => (707, 707, 1),
        Trend::SingleDown => (0, 1000, 1),
        Trend::DoubleDown => (0, 1000, 2),
        Trend::TripleDown => (0, 1000, 3),
        Trend::None => (0, 0, 0),
    }
}

/// Distance between neighbouring arrows of a double or triple.
const fn step(size: i16) -> i16 {
    size * 3 / 5
}

/// Width the arrows take; 0 when there is no trend.
#[must_use]
pub const fn width(trend: Trend, size: i16) -> i16 {
    let (_, _, count) = spec(trend);
    if count == 0 {
        0
    } else {
        size + (count as i16 - 1) * step(size)
    }
}

/// The arrows for `trend`, each in a `size`-pixel square, the first starting at `left`, centred
/// on `center_y`.
#[must_use]
pub fn arrows(trend: Trend, left: i16, center_y: i16, size: i16) -> Arrows {
    let (ux, uy, count) = spec(trend);
    let half = i32::from(size) / 2;
    let head = i32::from(size) * 2 / 5;
    let mut out = Arrows {
        count,
        ..Arrows::default()
    };

    for (i, arrow) in out.segments.iter_mut().take(count).enumerate() {
        let i = i32::try_from(i).unwrap_or(0);
        let cx = i32::from(left) + half + i * i32::from(step(size));
        let cy = i32::from(center_y);
        let at = |x: i32, y: i32| Point::new(to_i16(x), to_i16(y));

        let tip = (cx + ux * half / 1000, cy + uy * half / 1000);
        let tail = (cx - ux * half / 1000, cy - uy * half / 1000);
        let back = (tip.0 - ux * head / 1000, tip.1 - uy * head / 1000);
        let wing_a = (back.0 - uy * head / 1000, back.1 + ux * head / 1000);
        let wing_b = (back.0 + uy * head / 1000, back.1 - ux * head / 1000);

        *arrow = [
            Segment {
                from: at(tail.0, tail.1),
                to: at(tip.0, tip.1),
            },
            Segment {
                from: at(wing_a.0, wing_a.1),
                to: at(tip.0, tip.1),
            },
            Segment {
                from: at(wing_b.0, wing_b.1),
                to: at(tip.0, tip.1),
            },
        ];
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn no_trend_draws_nothing() {
        assert_eq!(width(Trend::None, 24), 0);
        assert_eq!(arrows(Trend::None, 0, 0, 24).count, 0);
    }

    #[test]
    fn flat_points_right_from_the_left_edge() {
        let flat = arrows(Trend::Flat, 10, 50, 24);
        assert_eq!(flat.count, 1);
        assert_eq!(
            flat.segments[0][0],
            Segment {
                from: Point::new(10, 50),
                to: Point::new(34, 50)
            }
        );
    }

    #[test]
    fn single_up_points_up() {
        let up = arrows(Trend::SingleUp, 0, 50, 20);
        let shaft = up.segments[0][0];
        assert_eq!(shaft.from.x, shaft.to.x);
        assert!(shaft.to.y < shaft.from.y);
    }

    #[test]
    fn a_triple_is_three_arrows_side_by_side() {
        let triple = arrows(Trend::TripleDown, 0, 50, 20);
        assert_eq!(triple.count, 3);
        assert_eq!(width(Trend::TripleDown, 20), 20 + 2 * 12);
        assert!(triple.segments[2][0].from.x > triple.segments[1][0].from.x);
    }
}
