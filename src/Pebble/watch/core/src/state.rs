//! What the watch holds: the newest reading and its graph (persisted across launches), the last
//! alert, a pending sign-in, and the phone's notice.

use crate::message::{Key, Message};
use crate::text::Text;

/// Five-minute slots in the graph: three hours.
pub const GRAPH_SLOTS: usize = 36;

/// Used only until a phone has said: the server's default stale window.
pub const DEFAULT_STALE_AFTER: u16 = 12 * 60;

/// A reading dated further ahead of the watch clock than this is refused: a wrong uploader clock
/// would otherwise hold the face on a reading that never ages, since an older one never replaces it.
pub const FUTURE_TOLERANCE_SECONDS: i64 = 5 * 60;

/// Prelude sends no end of an alert (its alert sink is fire-and-forget), so its alert lapses. The
/// other feeder's copy of an alert counts as the same one for as long.
pub const ALERT_SHOW_SECONDS: i64 = 10 * 60;

/// An alert of the server stays until it ends there. Without word from the server for this long, the
/// face says that it is the last one known.
pub const ALERT_CONFIRM_SECONDS: i64 = 10 * 60;

/// After a start, how long the phone has to answer before the face says that alerts do not work.
pub const ALERTS_START_SECONDS: u32 = 2 * 60;

/// Bump when an encoded [`Reading`] or [`Graph`] changes shape: a stored value of another schema
/// is dropped rather than misread.
pub const SCHEMA: u8 = 1;

/// Wire values: see `src/Pebble/README.md`.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
#[repr(u8)]
pub enum Trend {
    #[default]
    None = 0,
    TripleUp = 1,
    DoubleUp = 2,
    SingleUp = 3,
    FortyFiveUp = 4,
    Flat = 5,
    FortyFiveDown = 6,
    SingleDown = 7,
    DoubleDown = 8,
    TripleDown = 9,
}

impl Trend {
    pub(crate) const ALL: [Self; 10] = [
        Self::None,
        Self::TripleUp,
        Self::DoubleUp,
        Self::SingleUp,
        Self::FortyFiveUp,
        Self::Flat,
        Self::FortyFiveDown,
        Self::SingleDown,
        Self::DoubleDown,
        Self::TripleDown,
    ];

    #[must_use]
    pub fn from_wire(value: u32) -> Self {
        Self::ALL
            .into_iter()
            .find(|&t| u32::from(t.to_wire()) == value)
            .unwrap_or_default()
    }

    #[must_use]
    pub const fn to_wire(self) -> u8 {
        self as u8
    }
}

/// The reading's classification, made by the server or Prelude against the person's thresholds.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
#[repr(u8)]
pub enum Band {
    #[default]
    Unknown = 0,
    UrgentLow = 1,
    Low = 2,
    InRange = 3,
    High = 4,
    UrgentHigh = 5,
}

impl Band {
    pub(crate) const ALL: [Self; 6] = [
        Self::Unknown,
        Self::UrgentLow,
        Self::Low,
        Self::InRange,
        Self::High,
        Self::UrgentHigh,
    ];

    #[must_use]
    pub fn from_wire(value: u32) -> Self {
        Self::ALL
            .into_iter()
            .find(|&b| u32::from(b.to_wire()) == value)
            .unwrap_or_default()
    }

    #[must_use]
    pub const fn to_wire(self) -> u8 {
        self as u8
    }

    /// The word shown beside an out-of-range reading, so its urgency survives without colour.
    #[must_use]
    pub const fn label(self) -> Option<&'static [u8]> {
        match self {
            Self::UrgentLow => Some(b"URGENT LOW"),
            Self::Low => Some(b"LOW"),
            Self::High => Some(b"HIGH"),
            Self::UrgentHigh => Some(b"URGENT HIGH"),
            Self::Unknown | Self::InRange => None,
        }
    }

    #[must_use]
    pub const fn is_out_of_range(self) -> bool {
        self.label().is_some()
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
#[repr(u8)]
pub enum Source {
    #[default]
    None = 0,
    /// PebbleKit JS reading a Nocturne server.
    Nocturne = 1,
    /// Prelude on the phone, over PebbleKit Android.
    Prelude = 2,
}

impl Source {
    pub(crate) const ALL: [Self; 3] = [Self::None, Self::Nocturne, Self::Prelude];

    #[must_use]
    pub fn from_wire(value: u32) -> Self {
        Self::ALL
            .into_iter()
            .find(|&s| u32::from(s.to_wire()) == value)
            .unwrap_or_default()
    }

    #[must_use]
    pub const fn to_wire(self) -> u8 {
        self as u8
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, PartialOrd, Ord)]
#[repr(u8)]
pub enum AlertLevel {
    #[default]
    None = 0,
    Info = 1,
    Warning = 2,
    Urgent = 3,
}

impl AlertLevel {
    pub(crate) const ALL: [Self; 4] = [Self::None, Self::Info, Self::Warning, Self::Urgent];

    /// A level above the highest known reads as [`AlertLevel::Urgent`]: an unknown alert from a
    /// newer phone is not quietened.
    #[must_use]
    pub fn from_wire(value: u32) -> Self {
        Self::ALL
            .into_iter()
            .find(|&l| u32::from(l as u8) == value)
            .unwrap_or(Self::Urgent)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Reading {
    /// Unix seconds; 0 = no reading yet.
    pub time: u32,
    pub trend: Trend,
    pub band: Band,
    pub source: Source,
    /// Seconds after which the reading is stale.
    pub stale_after: u16,
    pub value: Text<8>,
    pub delta: Text<8>,
    pub loop_text: Text<28>,
}

impl Reading {
    pub const ENCODED_LEN: usize = 1 + 4 + 3 + 2 + 8 + 8 + 28;

    #[must_use]
    pub const fn new() -> Self {
        Self {
            time: 0,
            trend: Trend::None,
            band: Band::Unknown,
            source: Source::None,
            stale_after: DEFAULT_STALE_AFTER,
            value: Text::new(),
            delta: Text::new(),
            loop_text: Text::new(),
        }
    }

    #[must_use]
    pub fn encode(&self) -> [u8; Self::ENCODED_LEN] {
        let mut out = Writer::new([0; Self::ENCODED_LEN]);
        out.put(&[SCHEMA]);
        out.put(&self.time.to_le_bytes());
        out.put(&[
            self.trend.to_wire(),
            self.band.to_wire(),
            self.source.to_wire(),
        ]);
        out.put(&self.stale_after.to_le_bytes());
        out.put(self.value.raw());
        out.put(self.delta.raw());
        out.put(self.loop_text.raw());
        out.into_inner()
    }

    #[must_use]
    pub fn decode(bytes: &[u8]) -> Option<Self> {
        let mut input = Reader::new(bytes);
        if input.array::<1>()? != [SCHEMA] || bytes.len() != Self::ENCODED_LEN {
            return None;
        }
        let time = u32::from_le_bytes(input.array()?);
        let [trend, band, source] = input.array()?;
        Some(Self {
            time,
            trend: Trend::from_wire(u32::from(trend)),
            band: Band::from_wire(u32::from(band)),
            source: Source::from_wire(u32::from(source)),
            stale_after: u16::from_le_bytes(input.array()?),
            value: Text::from_raw(&input.array::<8>()?),
            delta: Text::from_raw(&input.array::<8>()?),
            loop_text: Text::from_raw(&input.array::<28>()?),
        })
    }
}

impl Default for Reading {
    fn default() -> Self {
        Self::new()
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Graph {
    /// One byte per five-minute slot, oldest first, the last at `end_time`: mg/dL halved, 1..=255;
    /// 0 = no reading in the slot.
    pub values: [u8; GRAPH_SLOTS],
    pub end_time: u32,
    /// The target range in mg/dL; 0 = not sent.
    pub range_low: u16,
    pub range_high: u16,
}

impl Graph {
    pub const ENCODED_LEN: usize = 1 + GRAPH_SLOTS + 4 + 2 + 2;

    #[must_use]
    pub const fn new() -> Self {
        Self {
            values: [0; GRAPH_SLOTS],
            end_time: 0,
            range_low: 0,
            range_high: 0,
        }
    }

    #[must_use]
    pub fn encode(&self) -> [u8; Self::ENCODED_LEN] {
        let mut out = Writer::new([0; Self::ENCODED_LEN]);
        out.put(&[SCHEMA]);
        out.put(&self.values);
        out.put(&self.end_time.to_le_bytes());
        out.put(&self.range_low.to_le_bytes());
        out.put(&self.range_high.to_le_bytes());
        out.into_inner()
    }

    #[must_use]
    pub fn decode(bytes: &[u8]) -> Option<Self> {
        let mut input = Reader::new(bytes);
        if input.array::<1>()? != [SCHEMA] || bytes.len() != Self::ENCODED_LEN {
            return None;
        }
        Some(Self {
            values: input.array()?,
            end_time: u32::from_le_bytes(input.array()?),
            range_low: u16::from_le_bytes(input.array()?),
            range_high: u16::from_le_bytes(input.array()?),
        })
    }

    /// Takes `values` right-aligned: the last byte sent is the slot at `end_time`.
    fn set_values(&mut self, values: &[u8], end_time: u32) {
        let count = values.len().min(GRAPH_SLOTS);
        let sent = values.get(values.len() - count..).unwrap_or_default();
        self.values = [0; GRAPH_SLOTS];
        if let Some(dest) = self.values.get_mut(GRAPH_SLOTS - count..) {
            dest.copy_from_slice(sent);
        }
        self.end_time = end_time;
    }
}

impl Default for Graph {
    fn default() -> Self {
        Self::new()
    }
}

/// The alert that one feeder holds open.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Alert {
    pub level: AlertLevel,
    /// Unix seconds at which it opened; 0 when the feeder does not say.
    pub opened: u32,
    /// Watch time it first arrived.
    pub received: i64,
    /// Watch time the feeder last said that it is open.
    pub confirmed: i64,
    pub text: Text<48>,
}

impl Alert {
    pub const ENCODED_LEN: usize = 1 + 1 + 4 + 8 + 48;

    #[must_use]
    pub const fn new() -> Self {
        Self {
            level: AlertLevel::None,
            opened: 0,
            received: 0,
            confirmed: 0,
            text: Text::new(),
        }
    }

    const fn is_open(&self) -> bool {
        !matches!(self.level, AlertLevel::None)
    }

    const fn is_confirmed(&self, now: i64) -> bool {
        now.saturating_sub(self.confirmed) <= ALERT_CONFIRM_SECONDS
    }

    /// Without `confirmed`: an alert read back after a restart is the last one known until the phone
    /// speaks.
    #[must_use]
    pub fn encode(&self) -> [u8; Self::ENCODED_LEN] {
        let mut out = Writer::new([0; Self::ENCODED_LEN]);
        out.put(&[SCHEMA, self.level as u8]);
        out.put(&self.opened.to_le_bytes());
        out.put(&self.received.to_le_bytes());
        out.put(self.text.raw());
        out.into_inner()
    }

    #[must_use]
    pub fn decode(bytes: &[u8]) -> Option<Self> {
        let mut input = Reader::new(bytes);
        if input.array::<1>()? != [SCHEMA] || bytes.len() != Self::ENCODED_LEN {
            return None;
        }
        let [level] = input.array()?;
        Some(Self {
            level: AlertLevel::from_wire(u32::from(level)),
            opened: u32::from_le_bytes(input.array()?),
            received: i64::from_le_bytes(input.array()?),
            confirmed: 0,
            text: Text::from_raw(&input.array::<48>()?),
        })
    }
}

/// What the footer shows of the alerts.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ShownAlert<'a> {
    pub level: AlertLevel,
    pub text: &'a Text<48>,
    /// The server has not said for a while whether it is still open.
    pub is_last_known: bool,
}

/// What [`GlucoseState::apply`] did.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Applied {
    /// Something on screen changed.
    pub redraw: bool,
    /// The reading or graph changed: persist them.
    pub persist: bool,
    /// The server's alert, or whether it sends any, changed: persist them.
    pub persist_alert: bool,
    /// A new alert arrived at this level.
    pub buzz: Option<AlertLevel>,
    /// PebbleKit JS has started: ask it for data.
    pub js_ready: bool,
    /// The phone asks for the health minutes from this Unix second on.
    pub health_from: Option<u32>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct GlucoseState {
    pub reading: Reading,
    pub graph: Graph,
    /// Each feeder's own, so that neither ends or hides what the other raised.
    prelude_alert: Alert,
    server_alert: Alert,
    /// Watch time from which the server's alerts are no longer known; 0 when it sends none.
    alerts_until: i64,
    pub auth_code: Text<16>,
    pub auth_url: Text<96>,
    pub notice: Text<64>,
    /// The last reading was refused as dated ahead, so the watch clock is probably behind.
    pub clock_behind: bool,
}

impl Default for GlucoseState {
    fn default() -> Self {
        Self::new()
    }
}

impl GlucoseState {
    #[must_use]
    pub const fn new() -> Self {
        Self {
            reading: Reading::new(),
            graph: Graph::new(),
            prelude_alert: Alert::new(),
            server_alert: Alert::new(),
            alerts_until: 0,
            auth_code: Text::new(),
            auth_url: Text::new(),
            notice: Text::new(),
            clock_behind: false,
        }
    }

    #[must_use]
    pub const fn has_reading(&self) -> bool {
        self.reading.time != 0
    }

    /// Seconds since the reading by the watch clock; a reading from the future reads as 0.
    #[must_use]
    pub fn age_seconds(&self, now: i64) -> i64 {
        if self.has_reading() {
            now.saturating_sub(i64::from(self.reading.time)).max(0)
        } else {
            0
        }
    }

    /// Stale once older than its window, or when dated beyond [`FUTURE_TOLERANCE_SECONDS`]: a
    /// reading held from before that check is not shown as current.
    #[must_use]
    pub fn is_stale(&self, now: i64) -> bool {
        self.has_reading()
            && (self.age_seconds(now) > i64::from(self.reading.stale_after)
                || i64::from(self.reading.time) > now.saturating_add(FUTURE_TOLERANCE_SECONDS))
    }

    /// The most severe open alert, and of two alike the newer one. One that is only the last known does
    /// not hide one that is known to be open.
    #[must_use]
    pub fn shown_alert(&self, now: i64) -> Option<ShownAlert<'_>> {
        let server = self.server_alert.is_open().then_some(&self.server_alert);
        let alert = [self.fresh_prelude_alert(now), server]
            .into_iter()
            .flatten()
            .filter(|alert| !alert.text.is_empty())
            .max_by_key(|alert| (alert.is_confirmed(now), alert.level, alert.received))?;
        Some(ShownAlert {
            level: alert.level,
            text: &alert.text,
            is_last_known: !alert.is_confirmed(now),
        })
    }

    fn fresh_prelude_alert(&self, now: i64) -> Option<&Alert> {
        Some(&self.prelude_alert).filter(|alert| {
            alert.is_open() && now.saturating_sub(alert.received) < ALERT_SHOW_SECONDS
        })
    }

    /// The person expects alerts from the server, and the phone has not read them in time.
    #[must_use]
    pub const fn alerts_not_working(&self, now: i64) -> bool {
        self.alerts_until != 0 && now >= self.alerts_until
    }

    /// The server's alert as it is persisted, and whether the server sends alerts.
    #[must_use]
    pub const fn server_alerts(&self) -> (&Alert, bool) {
        (&self.server_alert, self.alerts_until != 0)
    }

    /// Takes back what [`Self::server_alerts`] gave before a restart.
    pub fn restore_server_alerts(&mut self, alert: Alert, sends_alerts: bool, now: i64) {
        self.server_alert = alert;
        if sends_alerts {
            self.alerts_until = now.saturating_add(i64::from(ALERTS_START_SECONDS));
        }
    }

    /// Applies one message from the phone. A reading older than the one held is ignored, so
    /// Prelude and the server can both send without the older one winning.
    pub fn apply(&mut self, message: &impl Message, now: i64) -> Applied {
        let mut applied = Applied {
            js_ready: message.has(Key::JsReady),
            health_from: message.uint(Key::HealthFrom),
            ..Applied::default()
        };

        let forgotten = message.uint(Key::Forget).map(Source::from_wire);
        if forgotten.is_some_and(|source| source == self.reading.source) && self.has_reading() {
            self.reading = Reading::new();
            self.graph = Graph::new();
            applied.redraw = true;
            applied.persist = true;
        }

        match forgotten {
            Some(Source::Prelude) if self.prelude_alert.is_open() => {
                self.prelude_alert = Alert::new();
                applied.redraw = true;
            }
            Some(Source::Nocturne) if self.server_alert.is_open() || self.alerts_until != 0 => {
                self.server_alert = Alert::new();
                self.alerts_until = 0;
                applied.redraw = true;
                applied.persist_alert = true;
            }
            _ => {}
        }

        let clock_was_behind = self.clock_behind;
        if forgotten.is_some() {
            self.clock_behind = false;
        }
        if self.apply_reading(message, now) {
            applied.redraw = true;
            applied.persist = true;
        }
        applied.redraw |= self.clock_behind != clock_was_behind;

        self.apply_alert(message, now, &mut applied);

        if let Some(code) = message.text(Key::AuthCode) {
            self.auth_code.set(code);
            self.auth_url
                .set(message.text(Key::AuthUrl).unwrap_or_default());
            applied.redraw = true;
        }

        if let Some(notice) = message.text(Key::Notice) {
            self.notice.set(notice);
            applied.redraw = true;
        }

        applied
    }

    /// Prelude sends its alerts without a `Source`.
    fn apply_alert(&mut self, message: &impl Message, now: i64, applied: &mut Applied) {
        let from_server =
            message.uint(Key::Source).map(Source::from_wire) == Some(Source::Nocturne);

        if let Some(seconds) = message.uint(Key::AlertsFor).filter(|_| from_server) {
            let was_on = self.alerts_until != 0;
            let was_late = self.alerts_not_working(now);
            self.alerts_until = match seconds {
                0 => 0,
                // A feeder that cannot read the alerts sends 1, which is over at once.
                seconds => now.saturating_add(i64::from(seconds) - 1),
            };
            applied.persist_alert |= was_on != (self.alerts_until != 0);
            applied.redraw |= was_late != self.alerts_not_working(now);
        }

        let Some(level) = message.uint(Key::AlertLevel).map(AlertLevel::from_wire) else {
            return;
        };
        let (held, other) = if from_server {
            (self.server_alert, self.fresh_prelude_alert(now).copied())
        } else {
            (
                self.prelude_alert,
                Some(self.server_alert).filter(|alert| {
                    alert.is_open() && now.saturating_sub(alert.received) < ALERT_SHOW_SECONDS
                }),
            )
        };
        let mut alert = Alert {
            level,
            opened: message.uint(Key::AlertTime).unwrap_or(0),
            received: now,
            confirmed: now,
            text: Text::from_bytes(message.text(Key::AlertText).unwrap_or_default()),
        };
        if !alert.is_open() {
            alert = Alert::new();
        }

        // The server's alert comes again with every poll, and after a restart of either side.
        // Prelude sends one only to say it again.
        let is_held =
            from_server && held.is_open() && held.opened == alert.opened && held.text == alert.text;
        if is_held {
            alert.received = held.received;
        }
        // So when both hold the same alert already, Prelude wants it to buzz.
        let is_known = (is_held && level <= held.level)
            || other.is_some_and(|other| {
                let is_repeat = !from_server
                    && held.text == alert.text
                    && other.received.saturating_sub(held.received) < ALERT_SHOW_SECONDS;
                level <= other.level && alert.text == other.text && !is_repeat
            });
        if alert.is_open() && !is_known {
            applied.buzz = Some(level);
        }

        applied.redraw |= alert != held;
        if from_server {
            applied.persist_alert |= Alert {
                confirmed: held.confirmed,
                ..alert
            } != held;
            self.server_alert = alert;
        } else {
            self.prelude_alert = alert;
        }
    }

    /// True when the reading or graph changed. A reading dated in the future is refused, and one
    /// held from the future gives way to any reading. Sets [`Self::clock_behind`] by it.
    fn apply_reading(&mut self, message: &impl Message, now: i64) -> bool {
        let Some(time) = message.uint(Key::ReadingTime).filter(|&t| t != 0) else {
            return false;
        };
        let horizon = now.saturating_add(FUTURE_TOLERANCE_SECONDS);
        if i64::from(time) > horizon {
            self.clock_behind = true;
            return false;
        }
        if time < self.reading.time && i64::from(self.reading.time) <= horizon {
            return false;
        }
        self.clock_behind = false;

        let before = (self.reading, self.graph);
        self.reading = Reading {
            time,
            trend: Trend::from_wire(message.uint(Key::Trend).unwrap_or(0)),
            band: Band::from_wire(message.uint(Key::Status).unwrap_or(0)),
            source: Source::from_wire(message.uint(Key::Source).unwrap_or(0)),
            stale_after: message
                .uint(Key::StaleAfter)
                .filter(|&s| s > 0)
                .map_or(DEFAULT_STALE_AFTER, |s| {
                    u16::try_from(s).unwrap_or(u16::MAX)
                }),
            value: Text::from_bytes(message.text(Key::ValueText).unwrap_or_default()),
            delta: Text::from_bytes(message.text(Key::DeltaText).unwrap_or_default()),
            loop_text: Text::from_bytes(message.text(Key::LoopText).unwrap_or_default()),
        };

        if let (Some(values), Some(end)) = (message.bytes(Key::Graph), message.uint(Key::GraphEnd))
        {
            self.graph.set_values(values, end);
        }
        if let Some(low) = message.uint(Key::RangeLow) {
            self.graph.range_low = u16::try_from(low).unwrap_or(0);
        }
        if let Some(high) = message.uint(Key::RangeHigh) {
            self.graph.range_high = u16::try_from(high).unwrap_or(0);
        }
        (self.reading, self.graph) != before
    }
}

struct Writer<const N: usize> {
    buffer: [u8; N],
    at: usize,
}

impl<const N: usize> Writer<N> {
    const fn new(buffer: [u8; N]) -> Self {
        Self { buffer, at: 0 }
    }

    fn put(&mut self, bytes: &[u8]) {
        if let Some(dest) = self.buffer.get_mut(self.at..self.at + bytes.len()) {
            dest.copy_from_slice(bytes);
        }
        self.at += bytes.len();
    }

    const fn into_inner(self) -> [u8; N] {
        self.buffer
    }
}

struct Reader<'a> {
    bytes: &'a [u8],
}

impl<'a> Reader<'a> {
    const fn new(bytes: &'a [u8]) -> Self {
        Self { bytes }
    }

    fn array<const N: usize>(&mut self) -> Option<[u8; N]> {
        let (head, rest) = self.bytes.split_first_chunk::<N>()?;
        self.bytes = rest;
        Some(*head)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::message::Value;

    struct Fake<'a>(&'a [(Key, Value<'a>)]);

    impl Message for Fake<'_> {
        fn get(&self, key: Key) -> Option<Value<'_>> {
            self.0.iter().find(|(k, _)| *k == key).map(|(_, v)| *v)
        }
    }

    fn reading_message(time: u32) -> [(Key, Value<'static>); 9] {
        [
            (Key::Source, Value::Int(1)),
            (
                Key::ReadingTime,
                Value::Int(i32::try_from(time).unwrap_or(0)),
            ),
            (Key::ValueText, Value::Text(b"6.4")),
            (Key::DeltaText, Value::Text(b"+0.2")),
            (Key::Trend, Value::Int(5)),
            (Key::Status, Value::Int(3)),
            (Key::StaleAfter, Value::Int(1500)),
            (Key::Graph, Value::Bytes(&[60, 0, 64])),
            (Key::GraphEnd, Value::Int(i32::try_from(time).unwrap_or(0))),
        ]
    }

    #[test]
    fn apply_takes_a_reading_and_right_aligns_the_graph() {
        let mut state = GlucoseState::new();
        let applied = state.apply(&Fake(&reading_message(1_000)), 1_060);

        assert!(applied.redraw && applied.persist);
        assert_eq!(state.reading.value.as_bytes(), b"6.4");
        assert_eq!(state.reading.trend, Trend::Flat);
        assert_eq!(state.reading.band, Band::InRange);
        assert_eq!(state.reading.source, Source::Nocturne);
        assert_eq!(
            state.graph.values.get(GRAPH_SLOTS - 3..),
            Some(&[60, 0, 64][..])
        );
        assert_eq!(state.graph.values.first(), Some(&0));
    }

    #[test]
    fn apply_ignores_a_reading_older_than_the_one_held() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&reading_message(2_000)), 2_000);
        let applied = state.apply(&Fake(&reading_message(1_000)), 2_000);

        assert!(!applied.persist);
        assert_eq!(state.reading.time, 2_000);
    }

    #[test]
    fn the_same_reading_again_is_neither_redrawn_nor_persisted() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&reading_message(1_000)), 1_000);
        let applied = state.apply(&Fake(&reading_message(1_000)), 1_060);

        assert!(!applied.persist && !applied.redraw);
    }

    #[test]
    fn a_reading_from_the_future_is_refused() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&reading_message(1_000)), 1_000);
        let ahead = 1_000 + u32::try_from(FUTURE_TOLERANCE_SECONDS).unwrap_or(0) + 1;
        let applied = state.apply(&Fake(&reading_message(ahead)), 1_000);

        assert!(!applied.persist);
        assert_eq!(state.reading.time, 1_000);
    }

    #[test]
    fn a_refused_reading_marks_the_clock_until_one_is_accepted() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&reading_message(1_000)), 1_000);
        assert!(!state.clock_behind);

        let refused = state.apply(&Fake(&reading_message(2_000)), 1_000);
        assert!(state.clock_behind && refused.redraw && !refused.persist);
        assert!(!state.apply(&Fake(&reading_message(2_000)), 1_000).redraw);

        state.apply(&Fake(&reading_message(900)), 1_000);
        assert!(
            state.clock_behind,
            "an older reading that is ignored says nothing about the clock"
        );
        state.apply(&Fake(&[(Key::Notice, Value::Text(b""))]), 1_000);
        assert!(state.clock_behind);

        let accepted = state.apply(&Fake(&reading_message(1_000)), 1_000);
        assert!(!state.clock_behind);
        assert!(
            accepted.redraw && !accepted.persist,
            "the reading held already is accepted, and only the notice changes"
        );
    }

    #[test]
    fn forget_clears_the_clock_mark() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&reading_message(2_000)), 1_000);
        assert!(state.clock_behind);

        let applied = state.apply(&Fake(&[(Key::Forget, Value::Int(1))]), 1_000);
        assert!(!state.clock_behind && applied.redraw && !applied.persist);
    }

    #[test]
    fn a_reading_held_from_the_future_reads_as_stale() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&reading_message(10_000)), 10_000);
        assert!(!state.is_stale(10_000 - FUTURE_TOLERANCE_SECONDS));
        assert!(state.is_stale(10_000 - FUTURE_TOLERANCE_SECONDS - 1));
    }

    #[test]
    fn a_reading_held_from_the_future_gives_way_to_an_older_one() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&reading_message(10_000)), 10_000);
        let applied = state.apply(&Fake(&reading_message(2_000)), 2_000);

        assert!(applied.persist);
        assert_eq!(state.reading.time, 2_000);
    }

    #[test]
    fn forget_from_prelude_drops_its_alert_and_one_from_the_server_leaves_it() {
        let alert = [
            (Key::AlertLevel, Value::Int(3)),
            (Key::AlertText, Value::Text(b"Urgent low")),
        ];
        let mut state = GlucoseState::new();
        state.apply(&Fake(&alert), 1_000);

        state.apply(&Fake(&[(Key::Forget, Value::Int(1))]), 1_000);
        assert!(state.shown_alert(1_000).is_some());

        let applied = state.apply(&Fake(&[(Key::Forget, Value::Int(2))]), 1_000);
        assert!(applied.redraw && applied.buzz.is_none());
        assert!(state.shown_alert(1_000).is_none());

        let again = state.apply(&Fake(&[(Key::Forget, Value::Int(2))]), 1_000);
        assert!(
            !again.redraw,
            "there is nothing left to take off the screen"
        );
    }

    #[test]
    fn forget_drops_the_reading_and_graph_its_feeder_sent() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&reading_message(1_000)), 1_000);
        let other = state.apply(&Fake(&[(Key::Forget, Value::Int(2))]), 1_000);
        assert!(
            !other.persist,
            "Prelude forgetting leaves the server's reading"
        );

        let applied = state.apply(&Fake(&[(Key::Forget, Value::Int(1))]), 1_000);
        assert!(applied.persist && applied.redraw);
        assert!(!state.has_reading());
        assert_eq!(state.graph, Graph::new());

        let older = state.apply(&Fake(&reading_message(900)), 1_000);
        assert!(
            older.persist,
            "after forgetting, the next feeder's reading is taken even if older"
        );
    }

    #[test]
    fn stale_follows_the_phones_window_against_the_watch_clock() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&reading_message(1_000)), 1_000);

        assert!(!state.is_stale(1_000 + 1_500));
        assert!(state.is_stale(1_000 + 1_501));
        assert_eq!(
            state.age_seconds(900),
            0,
            "a reading ahead of the watch clock is not negative"
        );
    }

    #[test]
    fn a_reading_without_a_stale_window_uses_the_servers_default() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&[(Key::ReadingTime, Value::Uint(10))]), 10);
        assert_eq!(state.reading.stale_after, DEFAULT_STALE_AFTER);
    }

    #[test]
    fn an_alert_buzzes_and_lapses() {
        let mut state = GlucoseState::new();
        let applied = state.apply(
            &Fake(&[
                (Key::AlertLevel, Value::Uint(3)),
                (Key::AlertText, Value::Text(b"Urgent low")),
            ]),
            100,
        );

        assert_eq!(applied.buzz, Some(AlertLevel::Urgent));
        assert!(state.shown_alert(100 + ALERT_SHOW_SECONDS - 1).is_some());
        assert!(state.shown_alert(100 + ALERT_SHOW_SECONDS).is_none());
    }

    #[test]
    fn a_cleared_alert_does_not_buzz() {
        let mut state = GlucoseState::new();
        let applied = state.apply(&Fake(&[(Key::AlertLevel, Value::Uint(0))]), 100);
        assert_eq!(applied.buzz, None);
        assert!(state.shown_alert(100).is_none());
    }

    fn server_alert(level: i32, opened: i32, text: &[u8]) -> [(Key, Value<'_>); 5] {
        [
            (Key::Source, Value::Int(1)),
            (Key::AlertsFor, Value::Int(600)),
            (Key::AlertLevel, Value::Int(level)),
            (Key::AlertTime, Value::Int(opened)),
            (Key::AlertText, Value::Text(text)),
        ]
    }

    fn prelude_alert(level: u32, text: &[u8]) -> [(Key, Value<'_>); 2] {
        [
            (Key::AlertLevel, Value::Uint(level)),
            (Key::AlertText, Value::Text(text)),
        ]
    }

    #[test]
    fn the_servers_alert_buzzes_once_and_stays_until_it_ends() {
        let mut state = GlucoseState::new();
        let low = server_alert(3, 90, b"Urgent low");
        assert_eq!(state.apply(&Fake(&low), 100).buzz, Some(AlertLevel::Urgent));
        let again = state.apply(&Fake(&low), 400);
        assert_eq!((again.buzz, again.persist_alert), (None, false));
        assert!(state.shown_alert(100 + 2 * ALERT_SHOW_SECONDS).is_some());

        let ended = state.apply(&Fake(&server_alert(0, 0, b"")), 500);
        assert!(ended.redraw && ended.persist_alert && ended.buzz.is_none());
        assert!(state.shown_alert(500).is_none());
    }

    #[test]
    fn a_worse_or_a_new_alert_buzzes_and_a_milder_one_does_not() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&server_alert(2, 90, b"Low")), 100);
        assert_eq!(
            state.apply(&Fake(&server_alert(3, 90, b"Low")), 160).buzz,
            Some(AlertLevel::Urgent)
        );
        assert_eq!(
            state.apply(&Fake(&server_alert(2, 90, b"Low")), 220).buzz,
            None
        );
        assert_eq!(
            state.apply(&Fake(&server_alert(2, 200, b"Low")), 280).buzz,
            Some(AlertLevel::Warning)
        );
    }

    #[test]
    fn an_alert_that_sounds_again_after_a_snooze_buzzes_again() {
        let mut state = GlucoseState::new();
        let low = server_alert(3, 90, b"Urgent low");
        state.apply(&Fake(&low), 100);
        state.apply(&Fake(&server_alert(0, 0, b"")), 200);
        assert_eq!(state.apply(&Fake(&low), 900).buzz, Some(AlertLevel::Urgent));
    }

    #[test]
    fn one_alert_from_both_feeders_buzzes_once_in_either_order() {
        let server = server_alert(3, 90, b"Urgent low");
        let prelude = prelude_alert(3, b"Urgent low");
        let mut state = GlucoseState::new();
        assert!(state.apply(&Fake(&prelude), 100).buzz.is_some());
        assert_eq!(state.apply(&Fake(&server), 160).buzz, None);

        let mut state = GlucoseState::new();
        assert!(state.apply(&Fake(&server), 100).buzz.is_some());
        assert_eq!(state.apply(&Fake(&prelude), 160).buzz, None);
    }

    #[test]
    fn another_or_a_worse_alert_from_the_other_feeder_buzzes() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&prelude_alert(2, b"Low")), 100);
        for (level, text) in [(2, &b"No signal"[..]), (3, b"Low")] {
            let mut state = state;
            assert!(
                state
                    .apply(&Fake(&server_alert(level, 90, text)), 160)
                    .buzz
                    .is_some()
            );
        }
        let late = 100 + ALERT_SHOW_SECONDS;
        assert!(
            state
                .apply(&Fake(&server_alert(2, 90, b"Low")), late)
                .buzz
                .is_some()
        );
    }

    #[test]
    fn prelude_repeats_its_own_alert_with_a_buzz() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&prelude_alert(3, b"Urgent low")), 100);
        assert!(
            state
                .apply(&Fake(&prelude_alert(3, b"Urgent low")), 400)
                .buzz
                .is_some()
        );
    }

    #[test]
    fn prelude_repeats_an_alert_that_the_server_has_too() {
        let mut state = GlucoseState::new();
        let low = prelude_alert(3, b"Urgent low");
        assert!(state.apply(&Fake(&low), 100).buzz.is_some());
        let copy = server_alert(3, 90, b"Urgent low");
        assert!(state.apply(&Fake(&copy), 160).buzz.is_none());
        assert!(state.apply(&Fake(&low), 400).buzz.is_some());
        assert!(state.apply(&Fake(&low), 790).buzz.is_some());
    }

    #[test]
    fn an_old_alert_of_prelude_does_not_make_the_copy_of_a_new_one_a_repeat() {
        let mut state = GlucoseState::new();
        let low = prelude_alert(3, b"Urgent low");
        state.apply(&Fake(&low), 100);
        let new = server_alert(3, 90_000, b"Urgent low");
        assert!(state.apply(&Fake(&new), 90_010).buzz.is_some());
        assert!(state.apply(&Fake(&low), 90_020).buzz.is_none());
    }

    #[test]
    fn the_last_known_alert_does_not_hide_a_fresh_one() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&server_alert(3, 90, b"Urgent low")), 100);
        state.apply(&Fake(&prelude_alert(2, b"High")), 90_000);
        let shown = state.shown_alert(90_000).unwrap();
        assert_eq!(shown.text.as_bytes(), b"High");
        assert!(!shown.is_last_known);
        assert!(state.shown_alert(91_000).unwrap().is_last_known);
    }

    #[test]
    fn two_alerts_that_opened_together_each_buzz() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&server_alert(3, 90, b"Urgent low")), 100);
        let second = state.apply(&Fake(&server_alert(3, 90, b"Falling fast")), 160);
        assert!(second.buzz.is_some());
    }

    #[test]
    fn the_end_of_the_servers_alert_leaves_preludes() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&prelude_alert(2, b"High")), 100);
        state.apply(&Fake(&server_alert(3, 90, b"Urgent low")), 110);
        assert_eq!(
            state.shown_alert(110).unwrap().text.as_bytes(),
            b"Urgent low"
        );
        state.apply(&Fake(&server_alert(0, 0, b"")), 120);
        assert_eq!(state.shown_alert(120).unwrap().text.as_bytes(), b"High");
    }

    #[test]
    fn a_restart_keeps_the_servers_alert_without_a_buzz_and_marks_it() {
        let mut state = GlucoseState::new();
        let low = server_alert(3, 90, b"Urgent low");
        state.apply(&Fake(&low), 1_000);
        let (alert, sends) = state.server_alerts();
        let alert = Alert::decode(&alert.encode()).unwrap();

        let mut restarted = GlucoseState::new();
        restarted.restore_server_alerts(alert, sends, 2_000);
        assert!(restarted.shown_alert(2_000).unwrap().is_last_known);
        assert!(!restarted.alerts_not_working(2_000));
        assert!(restarted.alerts_not_working(2_000 + i64::from(ALERTS_START_SECONDS)));
        let confirmed = restarted.apply(&Fake(&low), 2_010);
        assert!(confirmed.buzz.is_none() && confirmed.redraw);
        assert!(!restarted.shown_alert(2_010).unwrap().is_last_known);
    }

    #[test]
    fn without_word_from_the_phone_the_alerts_do_not_work() {
        let mut state = GlucoseState::new();
        assert!(!state.alerts_not_working(1_000), "nobody turned them on");
        state.apply(&Fake(&server_alert(3, 90, b"Urgent low")), 1_000);
        assert!(!state.alerts_not_working(1_598));
        assert!(state.alerts_not_working(1_599));
        assert!(state.shown_alert(1_601).unwrap().is_last_known);

        let back = state.apply(&Fake(&server_alert(0, 0, b"")), 1_700);
        assert!(back.redraw && !state.alerts_not_working(1_700));
        let unread = [
            (Key::Source, Value::Int(1)),
            (Key::AlertsFor, Value::Int(1)),
        ];
        let unread = state.apply(&Fake(&unread), 1_750);
        assert!(unread.redraw && state.alerts_not_working(1_750));
        let off = [
            (Key::Source, Value::Int(1)),
            (Key::AlertsFor, Value::Int(0)),
        ];
        assert!(state.apply(&Fake(&off), 1_800).persist_alert);
        assert!(!state.alerts_not_working(9_000));
    }

    #[test]
    fn forgetting_the_server_drops_its_alert_and_expects_no_more() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&server_alert(3, 90, b"Urgent low")), 1_000);
        let applied = state.apply(&Fake(&[(Key::Forget, Value::Int(1))]), 1_010);
        assert!(applied.persist_alert && state.shown_alert(1_010).is_none());
        assert!(!state.alerts_not_working(9_000));
    }

    #[test]
    fn an_empty_auth_code_ends_the_sign_in() {
        let mut state = GlucoseState::new();
        state.apply(
            &Fake(&[
                (Key::AuthCode, Value::Text(b"ABCD-EFGH")),
                (Key::AuthUrl, Value::Text(b"x/oauth/device")),
            ]),
            0,
        );
        assert_eq!(state.auth_code.as_bytes(), b"ABCD-EFGH");
        state.apply(&Fake(&[(Key::AuthCode, Value::Text(b""))]), 0);
        assert!(state.auth_code.is_empty());
    }

    #[test]
    fn js_ready_is_reported() {
        let mut state = GlucoseState::new();
        assert!(
            state
                .apply(&Fake(&[(Key::JsReady, Value::Int(1))]), 0)
                .js_ready
        );
    }

    #[test]
    fn reading_and_graph_round_trip_through_persistence() {
        let mut state = GlucoseState::new();
        state.apply(&Fake(&reading_message(1_000)), 1_000);

        assert_eq!(
            Reading::decode(&state.reading.encode()),
            Some(state.reading)
        );
        assert_eq!(Graph::decode(&state.graph.encode()), Some(state.graph));
    }

    #[test]
    fn another_schema_is_not_misread() {
        let mut encoded = Reading::new().encode();
        if let Some(schema) = encoded.first_mut() {
            *schema = SCHEMA + 1;
        }
        assert_eq!(Reading::decode(&encoded), None);
        assert_eq!(Graph::decode(&[SCHEMA]), None);
    }
}
