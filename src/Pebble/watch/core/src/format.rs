//! The text the watch builds itself: the reading's age and the line under the value. Glucose
//! values and deltas arrive formatted from the phone.

use crate::state::Reading;
use crate::text::Text;

/// Appends an age: "now", "3 min", "2 h".
pub fn push_age<const N: usize>(out: &mut Text<N>, seconds: i64) {
    let minutes = seconds.max(0) / 60;
    if minutes < 1 {
        out.push(b"now");
    } else if minutes < 60 {
        out.push_u32(u32::try_from(minutes).unwrap_or(0));
        out.push(b" min");
    } else {
        out.push_u32(u32::try_from(minutes / 60).unwrap_or(u32::MAX));
        out.push(b" h");
    }
}

/// The line under the value: "Stale  25 min ago" once stale (no delta: it no longer describes
/// now), else the out-of-range word, the delta and the age.
#[must_use]
pub fn detail_line(reading: &Reading, stale: bool, age_seconds: i64) -> Text<48> {
    const GAP: &[u8] = b"  ";
    let mut out = Text::new();
    if stale {
        out.push(b"Stale");
        // A reading refused as dated in the future reads as stale with no age to give.
        if age_seconds > 0 {
            out.push(GAP);
            push_age(&mut out, age_seconds);
            out.push(b" ago");
        }
        return out;
    }
    if let Some(label) = reading.band.label() {
        out.push(label);
        out.push(GAP);
    }
    if !reading.delta.is_empty() {
        out.push(reading.delta.as_bytes());
        out.push(GAP);
    }
    push_age(&mut out, age_seconds);
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::state::Band;

    fn age(seconds: i64) -> Text<16> {
        let mut out = Text::new();
        push_age(&mut out, seconds);
        out
    }

    #[test]
    fn ages_read_in_minutes_then_hours() {
        assert_eq!(age(59).as_bytes(), b"now");
        assert_eq!(age(3 * 60 + 5).as_bytes(), b"3 min");
        assert_eq!(age(59 * 60).as_bytes(), b"59 min");
        assert_eq!(age(2 * 3600 + 120).as_bytes(), b"2 h");
    }

    #[test]
    fn detail_names_an_out_of_range_reading() {
        let reading = Reading {
            band: Band::UrgentLow,
            delta: Text::from_bytes(b"-0.3"),
            ..Reading::new()
        };
        assert_eq!(
            detail_line(&reading, false, 120).as_bytes(),
            b"URGENT LOW  -0.3  2 min"
        );
    }

    #[test]
    fn detail_in_range_shows_delta_and_age() {
        let reading = Reading {
            band: Band::InRange,
            delta: Text::from_bytes(b"+4"),
            ..Reading::new()
        };
        assert_eq!(detail_line(&reading, false, 0).as_bytes(), b"+4  now");
    }

    #[test]
    fn detail_of_a_stale_reading_drops_the_delta_and_the_band() {
        let reading = Reading {
            band: Band::Low,
            delta: Text::from_bytes(b"-2"),
            ..Reading::new()
        };
        assert_eq!(
            detail_line(&reading, true, 26 * 60).as_bytes(),
            b"Stale  26 min ago"
        );
        assert_eq!(
            detail_line(&reading, true, 0).as_bytes(),
            b"Stale",
            "a reading from the future has no age"
        );
    }
}
