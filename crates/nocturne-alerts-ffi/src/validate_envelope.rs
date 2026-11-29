//! `validate`: the save-time check of a rule's condition trees, documented in
//! the crate `README.md`.

use serde::Deserialize;
use serde_json::{Value, json};

use nocturne_alerts_core::model::ParseError;
use nocturne_alerts_core::paths::{AUTO_RESOLVE_ROOT, SNOOZE_ROOT};
use nocturne_alerts_core::renotify::validate_renotify;
use nocturne_alerts_core::validate::{snooze_tree, validate_node, validate_rule};

use crate::envelope::{ok, read_request};

#[derive(Deserialize)]
struct ValidateRequest {
    schema_version: i64,
    condition_type: String,
    #[serde(default)]
    condition_params: Value,
    /// A full condition node, checked when present and not null.
    #[serde(default)]
    auto_resolve_params: Option<Value>,
    /// Smart-snooze conditions, checked as the `composite{and}` they
    /// evaluate as ([`snooze_tree`]).
    #[serde(default)]
    snooze_conditions: Option<Vec<Value>>,
    /// The rule's `renotify`, checked when present and not null
    /// (engine-semantics.md §6.5.7).
    #[serde(default)]
    renotify: Option<Value>,
}

pub(crate) fn validate(request_json: &str) -> Result<Value, String> {
    let req: ValidateRequest = read_request(request_json, |r: &ValidateRequest| r.schema_version)?;

    let mut issues = Vec::new();
    push(
        &mut issues,
        "condition",
        validate_rule(&req.condition_type, &req.condition_params),
    );
    if let Some(node) = req.auto_resolve_params.filter(|v| !v.is_null()) {
        push(
            &mut issues,
            "auto_resolve",
            validate_node(&node, AUTO_RESOLVE_ROOT),
        );
    }
    if let Some(conditions) = req.snooze_conditions.filter(|c| !c.is_empty()) {
        push(
            &mut issues,
            "snooze",
            validate_node(&snooze_tree(&conditions), SNOOZE_ROOT),
        );
    }

    push(
        &mut issues,
        "renotify",
        validate_renotify(req.renotify.as_ref()),
    );

    Ok(ok(json!({ "valid": issues.is_empty(), "issues": issues })))
}

fn push(issues: &mut Vec<Value>, scope: &str, found: Vec<ParseError>) {
    issues.extend(found.into_iter().map(|e| {
        json!({
            "scope": scope,
            "path": e.path,
            "reason": e.reason.code(),
            "field": e.reason.field(),
        })
    }));
}
