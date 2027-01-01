//! One AppMessage from the phone, by key. The app reads it out of the SDK's dictionary; tests
//! build it from a list.

/// The message keys, as `src/pkjs/contract.json` defines them. The tests in [`crate::contract`]
/// hold this enum to it.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u32)]
pub enum Key {
    /// PebbleKit JS has started.
    JsReady,
    /// Watch to phone: send the current data now.
    Refresh,
    Source,
    /// Unix seconds of the reading.
    ReadingTime,
    ValueText,
    DeltaText,
    Trend,
    Status,
    StaleAfter,
    Graph,
    GraphEnd,
    RangeLow,
    RangeHigh,
    LoopText,
    AlertLevel,
    AlertText,
    AuthCode,
    AuthUrl,
    Notice,
    /// Phone to watch, a `Source`: drop the held reading and graph if that feeder sent them. It
    /// now reads another person, or none, and a newer-wins merge would keep the last one's glucose
    /// up until theirs went stale. 10019 to 10021 are PebbleKit JS's settings keys.
    Forget = 22,
    /// Phone to watch: send the minutes from this Unix second on. The phone asks only after the
    /// person turned it on, and the watch sends none unasked.
    HealthFrom = 24,
    HealthStart,
    HealthEnd,
    HealthSteps,
    HealthHeart,
    HealthAccess,
    /// Unix seconds at which the alert opened: the same alert sent again has the same one.
    AlertTime = 31,
    /// For how many seconds from now the alerts of the sender are known; 0 when it sends none.
    AlertsFor,
}

impl Key {
    pub const ALL: [Self; 28] = [
        Self::JsReady,
        Self::Refresh,
        Self::Source,
        Self::ReadingTime,
        Self::ValueText,
        Self::DeltaText,
        Self::Trend,
        Self::Status,
        Self::StaleAfter,
        Self::Graph,
        Self::GraphEnd,
        Self::RangeLow,
        Self::RangeHigh,
        Self::LoopText,
        Self::AlertLevel,
        Self::AlertText,
        Self::AuthCode,
        Self::AuthUrl,
        Self::Notice,
        Self::Forget,
        Self::HealthFrom,
        Self::HealthStart,
        Self::HealthEnd,
        Self::HealthSteps,
        Self::HealthHeart,
        Self::HealthAccess,
        Self::AlertTime,
        Self::AlertsFor,
    ];

    /// The key's number on the wire. Variants are named as in `package.json`.
    #[must_use]
    pub const fn id(self) -> u32 {
        10_000 + self as u32
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Value<'a> {
    Uint(u32),
    Int(i32),
    /// A C string's bytes, without the NUL.
    Text(&'a [u8]),
    Bytes(&'a [u8]),
}

pub trait Message {
    fn get(&self, key: Key) -> Option<Value<'_>>;

    fn has(&self, key: Key) -> bool {
        self.get(key).is_some()
    }

    /// A number at `key`. PebbleKit JS sends every number as a signed 32-bit integer and
    /// PebbleKit Android sends the width the companion chose; a negative number reads as 0.
    fn uint(&self, key: Key) -> Option<u32> {
        match self.get(key)? {
            Value::Uint(value) => Some(value),
            Value::Int(value) => Some(u32::try_from(value).unwrap_or(0)),
            Value::Text(_) | Value::Bytes(_) => None,
        }
    }

    fn text(&self, key: Key) -> Option<&[u8]> {
        match self.get(key)? {
            Value::Text(text) => Some(text),
            _ => None,
        }
    }

    fn bytes(&self, key: Key) -> Option<&[u8]> {
        match self.get(key)? {
            Value::Bytes(bytes) => Some(bytes),
            _ => None,
        }
    }
}
