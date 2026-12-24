#![allow(dead_code)]

//! Fetches the Nocturne V4 "widget-friendly" summary and writes it to the local file the taskbar
//! mod / Win11 widget read. The file IS the raw `V4SummaryResponse` from `GET /api/v4/summary`
//! (current glucose, history, IOB, COB, predictions, alarm) — no bespoke DTO; consumers parse the
//! V4 shape directly. We additionally parse out just `current` so the tray icon can render the
//! latest value. Values stay mg/dL (canonical V4 `sgv`); display-unit conversion is the
//! consumer's job.

use serde::Deserialize;

// History window to request (sparkline span). includePredictions=true is harmless when the tenant
// has no prediction engine — the field just comes back empty.
const SUMMARY_HOURS: u32 = 3;

/// Milligrams per decilitre in one millimole per litre of glucose, for consumers rendering a
/// display unit. Must equal `GlucoseConstants.MgdlPerMmol`, or the companion and the server
/// disagree about which side of a rounding boundary a reading falls on.
pub const MGDL_PER_MMOL: f64 = 18.0182;

/// `LOW` or `HIGH`, as the CGM shows a reading past what the sensor can measure, for the server's
/// `outsideSensorRange`. `None` for a measurement.
pub fn past_range_text(side: Option<&str>) -> Option<&'static str> {
    match side {
        Some("Below") => Some("LOW"),
        Some("Above") => Some("HIGH"),
        _ => None,
    }
}

/// The latest reading, parsed from the summary for the tray icon and the readout. `sgv`/`delta`
/// are mg/dL; display-unit conversion is the consumer's job.
#[derive(Clone, Debug, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CurrentBg {
    pub sgv_mgdl: f64,
    pub delta_mgdl: Option<f64>,
    pub direction: Option<String>,
    /// The side of the sensor's range glucose was past, so `sgv_mgdl` is a stand-in: `Below`, `Above`
    /// or a value a newer server sends.
    pub outside_sensor_range: Option<String>,
    pub mills: i64,
    /// The server's `GlucoseStatus` for this reading, passed through unparsed.
    pub status: Option<String>,
    /// The age past which the server calls a reading stale. `None` from an older server.
    pub stale_after_mills: Option<i64>,
}

// Tolerant: we only need `current` and its stale age here; everything else passes through to the file untouched.
#[derive(Deserialize)]
struct SummaryHead {
    current: Option<CurrentReading>,
    #[serde(rename = "staleAfterMills")]
    stale_after_mills: Option<i64>,
}
#[derive(Deserialize)]
struct CurrentReading {
    sgv: Option<f64>,
    delta: Option<f64>,
    direction: Option<String>,
    mills: Option<i64>,
    status: Option<String>,
    #[serde(rename = "outsideSensorRange")]
    outside_sensor_range: Option<String>,
}

impl SummaryHead {
    /// The current reading as a `CurrentBg`, or `None` when there is none or it has no `sgv`.
    fn into_current_bg(self) -> Option<CurrentBg> {
        let current = self.current?;
        Some(CurrentBg {
            sgv_mgdl: current.sgv?,
            delta_mgdl: current.delta,
            direction: current.direction,
            outside_sensor_range: current.outside_sensor_range,
            mills: current.mills.unwrap_or(0),
            status: current.status,
            stale_after_mills: self.stale_after_mills,
        })
    }
}

/// Reads the last-written glucose file and parses just `current` (None if the file is missing,
/// unreadable, or carries no current reading). Lets the UI show the latest value on launch,
/// before the first poll of the session completes.
pub fn read_current_from_file() -> Option<CurrentBg> {
    let bytes = std::fs::read(crate::glucose_file::glucose_file_path()).ok()?;
    serde_json::from_slice::<SummaryHead>(&bytes)
        .ok()?
        .into_current_bg()
}

/// Fetches `GET /api/v4/summary` and writes the raw response to the local file (atomic). Returns
/// the parsed current reading for the tray icon (None if the summary carries no `current`).
pub async fn poll_once(
    client: &reqwest::Client,
    server: &str,
    token: &str,
) -> Result<Option<CurrentBg>, String> {
    let server = server.trim_end_matches('/');
    let hours = SUMMARY_HOURS.to_string();
    let resp = client
        .get(format!("{server}/api/v4/summary"))
        .query(&[("hours", hours.as_str()), ("includePredictions", "true")])
        .bearer_auth(token)
        .send()
        .await
        .map_err(|e| format!("Could not reach {server}: {}", crate::error_chain(&e)))?;

    if !resp.status().is_success() {
        return Err(format!("summary returned HTTP {}", resp.status().as_u16()));
    }

    let body = resp
        .bytes()
        .await
        .map_err(|e| format!("Could not read summary response: {e}"))?;
    if body.is_empty() {
        return Err("summary response was empty".to_string());
    }
    crate::glucose_file::write_glucose_file(&body).map_err(|e| e.to_string())?;

    // Best-effort parse of just `current` for the tray icon; a parse miss never fails the write.
    let current = serde_json::from_slice::<SummaryHead>(&body)
        .ok()
        .and_then(SummaryHead::into_current_bg);
    Ok(current)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn current_status_reaches_the_readout_unchanged() {
        let head: SummaryHead =
            serde_json::from_str(r#"{"current":{"sgv":170,"mills":1,"status":"High"}}"#).unwrap();
        let bg = head.into_current_bg().unwrap();

        assert_eq!(serde_json::to_value(&bg).unwrap()["status"], "High");
    }

    #[test]
    fn the_side_past_the_sensors_range_reaches_the_readout() {
        let head: SummaryHead = serde_json::from_str(
            r#"{"current":{"sgv":401,"mills":1,"outsideSensorRange":"Above"}}"#,
        )
        .unwrap();
        let bg = head.into_current_bg().unwrap();

        assert_eq!(
            serde_json::to_value(&bg).unwrap()["outsideSensorRange"],
            "Above"
        );
    }

    #[test]
    fn the_served_stale_age_reaches_the_readout() {
        let head: SummaryHead =
            serde_json::from_str(r#"{"current":{"sgv":170,"mills":1},"staleAfterMills":720000}"#)
                .unwrap();
        let bg = head.into_current_bg().unwrap();

        assert_eq!(
            serde_json::to_value(&bg).unwrap()["staleAfterMills"],
            720_000
        );
    }

    #[test]
    fn an_older_server_leaves_the_stale_age_and_the_change_unknown() {
        let head: SummaryHead =
            serde_json::from_str(r#"{"current":{"sgv":170,"mills":1}}"#).unwrap();
        let bg = head.into_current_bg().unwrap();

        assert_eq!(bg.stale_after_mills, None);
        assert_eq!(bg.delta_mgdl, None);
    }

    #[test]
    fn no_current_reading_is_none() {
        let head: SummaryHead = serde_json::from_str(r#"{"staleAfterMills":720000}"#).unwrap();

        assert!(head.into_current_bg().is_none());
    }
}
