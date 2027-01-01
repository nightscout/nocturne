//! Holds the watch's half of the message to `src/pkjs/contract.json`, the one definition that
//! PebbleKit JS reads and Prelude tests against.

use std::collections::BTreeMap;
use std::format;
use std::string::String;
use std::vec::Vec;

use serde::Deserialize;

use crate::health::{self, Access};
use crate::message::Key;
use crate::state::{
    Alert, AlertLevel, Band, DEFAULT_STALE_AFTER, GRAPH_SLOTS, GlucoseState, Reading, Source, Trend,
};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Contract {
    keys: BTreeMap<String, Field>,
    enums: BTreeMap<String, BTreeMap<String, u32>>,
    slot_seconds: i64,
    default_stale_after_seconds: u16,
    no_steps: u8,
}

#[derive(Deserialize)]
struct Field {
    id: u32,
    to: String,
    bytes: Option<usize>,
}

fn contract() -> Contract {
    serde_json::from_str(include_str!("../../../src/pkjs/contract.json")).unwrap()
}

#[test]
fn the_watch_knows_every_key_that_is_not_a_setting() {
    let defined: BTreeMap<String, u32> = contract()
        .keys
        .into_iter()
        .filter(|(_, field)| field.to != "settings")
        .map(|(name, field)| (name, field.id))
        .collect();
    let known: BTreeMap<String, u32> = Key::ALL
        .into_iter()
        .map(|key| (format!("{key:?}"), key.id()))
        .collect();
    assert_eq!(known, defined);
}

/// Each name of the contract reads back, from its number, as the member of that name.
fn assert_enum<T: core::fmt::Debug>(name: &str, members: usize, from_wire: impl Fn(u32) -> T) {
    let contract = contract();
    let defined = contract.enums.get(name).unwrap();
    assert_eq!(defined.len(), members, "{name}");
    for (member, value) in defined {
        assert_eq!(
            &format!("{:?}", from_wire(*value)),
            member,
            "{name} {value}"
        );
    }
}

#[test]
fn the_enums_are_the_contracts() {
    assert_enum("Trend", Trend::ALL.len(), Trend::from_wire);
    assert_enum("Band", Band::ALL.len(), Band::from_wire);
    assert_enum("Source", Source::ALL.len(), Source::from_wire);
    assert_enum("AlertLevel", AlertLevel::ALL.len(), AlertLevel::from_wire);
    assert_enum("HealthAccess", Access::ALL.len(), |value| {
        Access::ALL
            .into_iter()
            .find(|&access| access as u32 == value)
            .unwrap()
    });
    assert_eq!(contract().enums.len(), 5);
}

#[test]
fn the_buffers_hold_what_the_contract_lets_a_feeder_send() {
    let reading = Reading::new();
    let state = GlucoseState::new();
    let held: Vec<(&str, usize)> = [
        ("ValueText", reading.value.raw().len()),
        ("DeltaText", reading.delta.raw().len()),
        ("Graph", GRAPH_SLOTS),
        ("LoopText", reading.loop_text.raw().len()),
        ("AlertText", Alert::default().text.raw().len()),
        ("AuthCode", state.auth_code.raw().len()),
        ("AuthUrl", state.auth_url.raw().len()),
        ("Notice", state.notice.raw().len()),
        ("HealthSteps", health::MAX_MINUTES),
        ("HealthHeart", health::MAX_MINUTES),
    ]
    .into();
    let contract = contract();
    for (name, bytes) in &held {
        assert_eq!(
            contract.keys.get(*name).unwrap().bytes,
            Some(*bytes),
            "{name}"
        );
    }
    let sized = contract.keys.values().filter(|f| f.bytes.is_some());
    assert_eq!(sized.count(), held.len());
}

#[test]
fn the_times_and_marks_are_the_contracts() {
    let contract = contract();
    assert_eq!(contract.no_steps, health::NO_STEPS);
    assert_eq!(contract.slot_seconds, crate::graph::SLOT_SECONDS);
    assert_eq!(contract.default_stale_after_seconds, DEFAULT_STALE_AFTER);
}
