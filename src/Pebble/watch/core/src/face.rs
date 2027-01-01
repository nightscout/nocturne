//! What the face shows, decided from the state: which body, and what the footer says.

use core::ffi::CStr;

use crate::state::{GlucoseState, ShownAlert, Source};
use crate::text::Text;

/// The area between the time and the footer.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Body<'a> {
    /// The phone is signing in to a Nocturne server: go to `url`, enter `code`.
    SignIn {
        url: &'a Text<96>,
        code: &'a Text<16>,
    },
    /// No reading has ever arrived.
    Waiting(Waiting<'a>),
    Reading,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Waiting<'a> {
    NoPhone,
    Notice(&'a Text<64>),
    ForPhone,
}

impl Waiting<'_> {
    #[must_use]
    pub fn text(&self) -> &CStr {
        match self {
            Self::NoPhone => c"No phone connection",
            Self::Notice(notice) => notice.as_c_str(),
            Self::ForPhone => c"Waiting for glucose from the phone",
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Footer<'a> {
    Alert(ShownAlert<'a>),
    /// `left` at the left; `right` (IOB and COB) at the right, when there is one.
    Line {
        left: FooterLeft<'a>,
        right: Option<&'a Text<28>>,
    },
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum FooterLeft<'a> {
    /// The phone link is down: the user can fix it, unlike a stale sensor.
    NoPhone,
    /// Readings are refused: see [`GlucoseState::clock_behind`].
    ClockBehind,
    /// The person expects alerts from the server and none could come now.
    AlertsNotWorking,
    /// Why a stale reading is not updating, as the phone reported it.
    Notice(&'a Text<64>),
    Date,
}

/// A sign-in code comes from PebbleKit JS, so it gives way only to a fresh reading from another
/// feeder: Prelude's glucose is not hidden behind a sign-in the person may not want.
#[must_use]
pub fn body(state: &GlucoseState, now: i64, phone_connected: bool) -> Body<'_> {
    let fed_by_another =
        state.reading.source != Source::Nocturne && state.has_reading() && !state.is_stale(now);
    if !state.auth_code.is_empty() && !fed_by_another {
        return Body::SignIn {
            url: &state.auth_url,
            code: &state.auth_code,
        };
    }
    if state.has_reading() {
        return Body::Reading;
    }
    Body::Waiting(if !phone_connected {
        Waiting::NoPhone
    } else if !state.notice.is_empty() {
        Waiting::Notice(&state.notice)
    } else {
        Waiting::ForPhone
    })
}

#[must_use]
pub fn footer(state: &GlucoseState, now: i64, phone_connected: bool) -> Footer<'_> {
    if let Some(alert) = state.shown_alert(now) {
        return Footer::Alert(alert);
    }
    let left = if !phone_connected {
        FooterLeft::NoPhone
    } else if state.clock_behind {
        FooterLeft::ClockBehind
    } else if state.alerts_not_working(now) {
        FooterLeft::AlertsNotWorking
    } else if state.is_stale(now) && !state.notice.is_empty() {
        FooterLeft::Notice(&state.notice)
    } else {
        FooterLeft::Date
    };
    let loop_text = &state.reading.loop_text;
    let right = (matches!(left, FooterLeft::Date) && !state.is_stale(now) && !loop_text.is_empty())
        .then_some(loop_text);
    Footer::Line { left, right }
}

/// The sign-in address as the host and the rest, one line each: wrapping it would break the host
/// at a hyphen the address does not have. The rest is borrowed from `url`, which already ends in a
/// NUL, so the sign-in screen holds one copy of the address on the 2 KB stack, not two.
#[must_use]
pub fn address_lines(url: &Text<96>) -> (Text<96>, &CStr) {
    let bytes = url.as_bytes();
    let split = bytes.iter().position(|&b| b == b'/').unwrap_or(bytes.len());
    let host = Text::from_bytes(bytes.get(..split).unwrap_or_default());
    let path = url
        .raw()
        .get(split..)
        .and_then(|rest| CStr::from_bytes_until_nul(rest).ok())
        .unwrap_or(c"");
    (host, path)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::state::{ALERTS_START_SECONDS, Alert, AlertLevel, Reading, Source};

    fn with_reading(time: u32) -> GlucoseState {
        let mut state = GlucoseState::new();
        state.reading = Reading {
            time,
            stale_after: 600,
            loop_text: Text::from_bytes(b"IOB 1.25U"),
            ..Reading::new()
        };
        state
    }

    #[test]
    fn a_sign_in_takes_the_body_over_the_servers_own_reading() {
        let mut state = with_reading(100);
        state.reading.source = Source::Nocturne;
        state.auth_code.set(b"ABCD-EFGH");
        assert!(matches!(body(&state, 100, true), Body::SignIn { .. }));
    }

    #[test]
    fn a_fresh_prelude_reading_is_not_hidden_by_a_sign_in() {
        let mut state = with_reading(100);
        state.reading.source = Source::Prelude;
        state.auth_code.set(b"ABCD-EFGH");
        assert_eq!(body(&state, 100, true), Body::Reading);
        assert!(
            matches!(body(&state, 100 + 601, true), Body::SignIn { .. }),
            "once Prelude's reading is stale, the sign-in shows"
        );
    }

    #[test]
    fn waiting_says_why() {
        let mut state = GlucoseState::new();
        assert_eq!(body(&state, 0, false), Body::Waiting(Waiting::NoPhone));
        assert_eq!(body(&state, 0, true), Body::Waiting(Waiting::ForPhone));
        state.notice.set(b"Cannot reach the server");
        assert_eq!(
            body(&state, 0, true),
            Body::Waiting(Waiting::Notice(&state.notice))
        );
    }

    #[test]
    fn the_footer_names_a_lost_phone_link() {
        let state = with_reading(100);
        assert_eq!(
            footer(&state, 100, false),
            Footer::Line {
                left: FooterLeft::NoPhone,
                right: None
            }
        );
    }

    #[test]
    fn the_footer_shows_the_date_and_iob_while_fresh() {
        let state = with_reading(100);
        assert_eq!(
            footer(&state, 100, true),
            Footer::Line {
                left: FooterLeft::Date,
                right: Some(&state.reading.loop_text)
            }
        );
    }

    #[test]
    fn a_stale_reading_hides_iob_and_cob() {
        let state = with_reading(100);
        assert_eq!(
            footer(&state, 100 + 601, true),
            Footer::Line {
                left: FooterLeft::Date,
                right: None
            }
        );
    }

    #[test]
    fn a_stale_reading_shows_the_phones_notice() {
        let mut state = with_reading(100);
        state.notice.set(b"Cannot reach the server");
        assert_eq!(
            footer(&state, 100 + 601, true),
            Footer::Line {
                left: FooterLeft::Notice(&state.notice),
                right: None
            }
        );
    }

    #[test]
    fn a_clock_that_is_behind_replaces_the_date_and_iob_at_once() {
        let mut state = with_reading(100);
        state.clock_behind = true;
        state.notice.set(b"Cannot reach the server");
        let expected = Footer::Line {
            left: FooterLeft::ClockBehind,
            right: None,
        };
        assert_eq!(footer(&state, 100, true), expected, "while fresh");
        assert_eq!(footer(&state, 100 + 601, true), expected, "while stale");
        assert_eq!(
            footer(&state, 100, false),
            Footer::Line {
                left: FooterLeft::NoPhone,
                right: None
            }
        );
    }

    #[test]
    fn an_alert_takes_the_footer() {
        let mut state = with_reading(100);
        state.clock_behind = true;
        state.restore_server_alerts(urgent_low(), true, 100);
        let Footer::Alert(shown) = footer(&state, 101, true) else {
            panic!("the footer shows no alert");
        };
        assert_eq!(shown.level, AlertLevel::Urgent);
        assert_eq!(shown.text.as_bytes(), b"Urgent low");
    }

    fn urgent_low() -> Alert {
        Alert {
            level: AlertLevel::Urgent,
            received: 100,
            text: Text::from_bytes(b"Urgent low"),
            ..Alert::new()
        }
    }

    #[test]
    fn a_fresh_reading_does_not_hide_that_alerts_do_not_work() {
        let mut state = with_reading(100);
        state.restore_server_alerts(Alert::new(), true, 100);
        assert!(matches!(
            footer(&state, 101, true),
            Footer::Line {
                left: FooterLeft::Date,
                right: Some(_)
            }
        ));
        let late = 101 + i64::from(ALERTS_START_SECONDS);
        assert_eq!(
            footer(&state, late, true),
            Footer::Line {
                left: FooterLeft::AlertsNotWorking,
                right: None
            }
        );
    }

    #[test]
    fn the_address_splits_at_its_path() {
        let url = Text::from_bytes(b"you.nocturne.run/oauth/device");
        let (host, path) = address_lines(&url);
        assert_eq!(host.as_bytes(), b"you.nocturne.run");
        assert_eq!(path.to_bytes(), b"/oauth/device");
    }

    #[test]
    fn an_address_without_a_path_is_all_host() {
        let url = Text::from_bytes(b"localhost:1612");
        let (host, path) = address_lines(&url);
        assert_eq!(host.as_bytes(), b"localhost:1612");
        assert!(path.is_empty());
    }

    #[test]
    fn a_long_address_keeps_its_path() {
        let url = Text::from_bytes(b"nocturne.a-long-family-name.duckdns.org/oauth/device");
        let (host, path) = address_lines(&url);
        assert_eq!(host.as_bytes(), b"nocturne.a-long-family-name.duckdns.org");
        assert_eq!(path.to_bytes(), b"/oauth/device");
    }
}
