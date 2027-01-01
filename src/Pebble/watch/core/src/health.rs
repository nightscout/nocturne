//! Which health minutes to send. The phone says from where; the watch keeps no position, so a lost
//! answer or a restart costs nothing but asking again.

/// The most minutes in one answer. The firmware reads its whole minute file for each request,
/// however few minutes it asks for, so a few long answers cost less than many short ones.
pub const MAX_MINUTES: usize = 120;

/// The steps of a minute the watch has no data for.
pub const NO_STEPS: u8 = 255;

const MINUTE: i64 = 60;

/// Whether the watch lets this app read health data. A watch that does always has the minute that is
/// running, so no minutes at all means a refusal, no data, or a read that failed.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum Access {
    Allowed = 0,
    Refused = 1,
    /// The watch has no health service, or it is off or still starting.
    Unsupported = 2,
}

impl Access {
    #[cfg(test)]
    pub(crate) const ALL: [Self; 3] = [Self::Allowed, Self::Refused, Self::Unsupported];

    /// From the SDK's `HealthServiceAccessibilityMask` of the steps of today.
    #[must_use]
    pub const fn from_mask(mask: u32) -> Self {
        const AVAILABLE: u32 = 1 << 0;
        const NO_PERMISSION: u32 = 1 << 1;
        if mask & NO_PERMISSION != 0 {
            Self::Refused
        } else if mask & AVAILABLE != 0 {
            Self::Allowed
        } else {
            Self::Unsupported
        }
    }
}

/// The start of the minute of `time`.
#[must_use]
pub const fn minute_of(time: i64) -> i64 {
    time / MINUTE * MINUTE
}

/// How many of the `count` minutes that the firmware gave from `first` on may be sent, and from when
/// the phone asks next.
///
/// The firmware's history ends with the minute that is still running. Its steps so far would be
/// stored as its total, so this stops before it, and before the minute that has only just ended. The
/// firmware is asked with no end, and its answer is cut here: older ones move the end they were given
/// when their history starts later than asked. `first` is past the minute that was asked for only when
/// there is nothing between the two.
#[must_use]
pub fn finished(first: i64, count: usize, now: i64) -> (usize, i64) {
    let end = minute_of(now) - MINUTE;
    let before_end = usize::try_from((end - first) / MINUTE).unwrap_or(0);
    let count = count.min(MAX_MINUTES).min(before_end);
    let next = first + MINUTE * i64::try_from(count).unwrap_or(0);
    (count, if count == 0 { next.min(end) } else { next })
}

/// What the firmware recorded for one minute.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Minute {
    pub steps: u8,
    pub heart_rate: u8,
    /// The firmware marks a minute with no data, and fills its fields with rubbish.
    pub is_invalid: bool,
}

/// The two byte arrays of an answer.
#[derive(Clone, Copy, Debug)]
pub struct Minutes {
    steps: [u8; MAX_MINUTES],
    heart_rate: [u8; MAX_MINUTES],
    len: usize,
}

impl Default for Minutes {
    fn default() -> Self {
        Self::new()
    }
}

impl Minutes {
    #[must_use]
    pub const fn new() -> Self {
        Self {
            steps: [NO_STEPS; MAX_MINUTES],
            heart_rate: [0; MAX_MINUTES],
            len: 0,
        }
    }

    /// Holds `minutes` instead of what was held. In place, because the older watches have a 2 KB stack.
    pub fn set(&mut self, minutes: impl Iterator<Item = Minute>) {
        self.len = 0;
        for ((minute, steps), heart_rate) in minutes.zip(&mut self.steps).zip(&mut self.heart_rate)
        {
            (*steps, *heart_rate) = if minute.is_invalid {
                (NO_STEPS, 0)
            } else {
                (minute.steps, minute.heart_rate)
            };
            self.len += 1;
        }
    }

    #[must_use]
    pub fn steps(&self) -> &[u8] {
        self.steps.get(..self.len).unwrap_or_default()
    }

    #[must_use]
    pub fn heart_rate(&self) -> &[u8] {
        self.heart_rate.get(..self.len).unwrap_or_default()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOON: i64 = 1_800_000_000;

    #[test]
    fn the_running_minute_and_the_one_just_ended_are_not_sent() {
        assert_eq!(finished(NOON - 600, 11, NOON + 59), (9, NOON - 60));
        assert_eq!(finished(NOON - 600, 12, NOON + 60), (10, NOON));
    }

    #[test]
    fn a_history_that_starts_later_than_asked_is_cut_at_the_same_end() {
        assert_eq!(finished(NOON - 120, 3, NOON + 30), (1, NOON - 60));
        assert_eq!(finished(NOON, 1, NOON + 30), (0, NOON - 60));
    }

    #[test]
    fn an_answer_holds_at_most_two_hours() {
        assert_eq!(
            finished(NOON - 86_400, 500, NOON),
            (MAX_MINUTES, NOON - 86_400 + 7_200)
        );
    }

    #[test]
    fn a_minute_without_data_is_marked_and_is_not_zero_steps() {
        let mut minutes = Minutes::new();
        minutes.set(
            [
                Minute {
                    steps: 12,
                    heart_rate: 71,
                    is_invalid: false,
                },
                Minute {
                    steps: 255,
                    heart_rate: 255,
                    is_invalid: true,
                },
                Minute {
                    steps: 0,
                    heart_rate: 0,
                    is_invalid: false,
                },
            ]
            .into_iter(),
        );
        assert_eq!(minutes.steps(), [12, NO_STEPS, 0]);
        assert_eq!(minutes.heart_rate(), [71, 0, 0]);
    }

    #[test]
    fn more_minutes_than_fit_are_left_for_the_next_request() {
        let minute = Minute {
            steps: 1,
            heart_rate: 0,
            is_invalid: false,
        };
        let mut minutes = Minutes::new();
        minutes.set([minute; MAX_MINUTES + 5].into_iter());
        assert_eq!(minutes.steps().len(), MAX_MINUTES);
        minutes.set([minute; 3].into_iter());
        assert_eq!(minutes.steps(), [1, 1, 1]);
    }

    #[test]
    fn a_failed_read_is_told_from_a_refusal_and_from_no_health_data() {
        assert_eq!(Access::from_mask(1), Access::Allowed);
        assert_eq!(Access::from_mask(2), Access::Refused);
        assert_eq!(Access::from_mask(4), Access::Unsupported);
        assert_eq!(Access::from_mask(8), Access::Unsupported);
        assert_eq!(Access::from_mask(0), Access::Unsupported);
    }
}
