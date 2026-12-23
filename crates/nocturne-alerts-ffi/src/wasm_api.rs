//! Browser surface, enabled by the `wasm` feature: the docs portal runs the
//! real engine against fixture traces rather than a copy of its semantics.
//!
//! Same envelopes as the C ABI, through the same handlers, so the browser is
//! one more consumer of the one wire contract. Only the entry points the
//! simulator calls are exported, and the lifecycle action, which is the
//! contract every host's acknowledgement and snooze go through.

use wasm_bindgen::prelude::wasm_bindgen;

use crate::{envelope_string, replay_envelope, tracker_envelope, validate_envelope};

/// `nocturne_alerts_replay`.
#[wasm_bindgen]
#[must_use]
pub fn replay(request_json: &str) -> String {
    envelope_string(|| replay_envelope::replay(request_json))
}

/// `nocturne_alerts_validate`.
#[wasm_bindgen]
#[must_use]
pub fn validate(request_json: &str) -> String {
    envelope_string(|| validate_envelope::validate(request_json))
}

/// `nocturne_alerts_tracker_act`.
#[wasm_bindgen]
#[must_use]
pub fn tracker_act(request_json: &str) -> String {
    envelope_string(|| tracker_envelope::act(request_json))
}

/// `nocturne_alerts_version`: a plain version string, not JSON.
#[wasm_bindgen]
#[must_use]
pub fn version() -> String {
    env!("CARGO_PKG_VERSION").to_owned()
}

/// `nocturne_alerts_renotify_limits`: a JSON object.
#[wasm_bindgen]
#[must_use]
pub fn renotify_limits() -> String {
    nocturne_alerts_core::renotify::limits_json().to_string()
}

/// `nocturne_alerts_clock_tolerance_ms`, as a JavaScript number.
#[wasm_bindgen]
#[must_use]
pub fn clock_tolerance_ms() -> f64 {
    i32::try_from(nocturne_alerts_core::clock_anomaly::CLOCK_TOLERANCE.num_milliseconds())
        .map_or(f64::MAX, f64::from)
}

/// `nocturne_alerts_hold_bound_ms`, as a JavaScript number.
#[wasm_bindgen]
#[must_use]
pub fn hold_bound_ms() -> f64 {
    i32::try_from(nocturne_alerts_core::excursion::HOLD_BOUND.num_milliseconds())
        .map_or(f64::MAX, f64::from)
}

/// `nocturne_alerts_long_gap_ms`, as a JavaScript number.
#[wasm_bindgen]
#[must_use]
pub fn long_gap_ms() -> f64 {
    i32::try_from(nocturne_alerts_core::long_gap::LONG_GAP.num_milliseconds())
        .map_or(f64::MAX, f64::from)
}
