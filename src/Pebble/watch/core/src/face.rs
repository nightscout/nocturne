//! What the face shows, decided from the state: which body, and what the footer says.

use core::ffi::CStr;

use crate::state::{AlertLevel, GlucoseState};
use crate::text::Text;

/// The area between the time and the footer.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Body<'a> {
    /// The phone is signing in to a Nocturne server: go to `url`, enter `code`.
    SignIn {
        url: &'a Text<48>,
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
    Alert {
        level: AlertLevel,
        text: &'a Text<48>,
    },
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
    /// Why a stale reading is not updating, as the phone reported it.
    Notice(&'a Text<64>),
    Date,
}

#[must_use]
pub fn body(state: &GlucoseState, phone_connected: bool) -> Body<'_> {
    if !state.auth_code.is_empty() {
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
    if state.alert_showing(now) {
        return Footer::Alert {
            level: state.alert.level,
            text: &state.alert.text,
        };
    }
    let left = if !phone_connected {
        FooterLeft::NoPhone
    } else if state.is_stale(now) && !state.notice.is_empty() {
        FooterLeft::Notice(&state.notice)
    } else {
        FooterLeft::Date
    };
    let loop_text = &state.reading.loop_text;
    let right = (matches!(left, FooterLeft::Date) && !loop_text.is_empty()).then_some(loop_text);
    Footer::Line { left, right }
}

/// The sign-in address as the host and the rest, one line each: wrapping it would break the host
/// at a hyphen the address does not have.
#[must_use]
pub fn address_lines(url: &Text<48>) -> (Text<48>, Text<48>) {
    let bytes = url.as_bytes();
    let split = bytes.iter().position(|&b| b == b'/').unwrap_or(bytes.len());
    let (host, path) = bytes.split_at(split);
    (Text::from_bytes(host), Text::from_bytes(path))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::state::{Alert, Reading};

    fn with_reading(time: u32) -> GlucoseState {
        GlucoseState {
            reading: Reading {
                time,
                stale_after: 600,
                loop_text: Text::from_bytes(b"IOB 1.25U"),
                ..Reading::new()
            },
            ..GlucoseState::new()
        }
    }

    #[test]
    fn a_sign_in_takes_the_body_even_over_a_reading() {
        let mut state = with_reading(100);
        state.auth_code.set(b"ABCD-EFGH");
        assert!(matches!(body(&state, true), Body::SignIn { .. }));
    }

    #[test]
    fn waiting_says_why() {
        let mut state = GlucoseState::new();
        assert_eq!(body(&state, false), Body::Waiting(Waiting::NoPhone));
        assert_eq!(body(&state, true), Body::Waiting(Waiting::ForPhone));
        state.notice.set(b"Cannot reach the server");
        assert_eq!(
            body(&state, true),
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
    fn an_alert_takes_the_footer() {
        let mut state = with_reading(100);
        state.alert = Alert {
            level: AlertLevel::Urgent,
            received: 100,
            text: Text::from_bytes(b"Urgent low"),
        };
        assert!(matches!(
            footer(&state, 101, true),
            Footer::Alert {
                level: AlertLevel::Urgent,
                ..
            }
        ));
    }

    #[test]
    fn the_address_splits_at_its_path() {
        let (host, path) = address_lines(&Text::from_bytes(b"you.nocturne.run/oauth/device"));
        assert_eq!(host.as_bytes(), b"you.nocturne.run");
        assert_eq!(path.as_bytes(), b"/oauth/device");
    }

    #[test]
    fn an_address_without_a_path_is_all_host() {
        let (host, path) = address_lines(&Text::from_bytes(b"localhost:1612"));
        assert_eq!(host.as_bytes(), b"localhost:1612");
        assert!(path.is_empty());
    }
}
