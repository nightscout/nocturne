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
    /// When the reading was taken, by this device's clock (see `ServerClock`), so its age is the
    /// device's time less this. 0 when the server gave no time.
    pub mills: i64,
    /// The server's `GlucoseStatus` for this reading, passed through unparsed.
    pub status: Option<String>,
    /// The age past which the server calls a reading stale. `None` from an older server.
    pub stale_after_mills: Option<i64>,
}

/// How a time the server gave reads on this device's clock.
enum ServerClock {
    /// The summary was asked for at this time. The answer's `serverMills` is later than that, so a
    /// slow answer makes a reading look older and never newer.
    AskedAt(i64),
    /// The summary was written to disk at this time. The device's clock may have been set since, so
    /// a reading gets the older of its two ages: by this difference, and by the clock as it is.
    WrittenAt(i64),
}

impl ServerClock {
    fn to_device(&self, mills: i64, server_mills: Option<i64>) -> i64 {
        let Some(server) = server_mills.filter(|&served| served > 0 && mills > 0) else {
            return mills;
        };
        match self {
            Self::AskedAt(asked) => mills - server + asked,
            Self::WrittenAt(written) => mills.min(mills - server + written),
        }
    }
}

fn epoch_millis(time: std::time::SystemTime) -> i64 {
    time.duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

// Tolerant: we only need `current` and its stale age here; everything else passes through to the file untouched.
#[derive(Deserialize)]
struct SummaryHead {
    current: Option<CurrentReading>,
    #[serde(rename = "staleAfterMills")]
    stale_after_mills: Option<i64>,
    #[serde(rename = "serverMills")]
    server_mills: Option<i64>,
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
    /// The current reading as a `CurrentBg`, or `None` when there is none or it has no value, which
    /// a server from before the summary left such a reading out sends as 0.
    fn into_current_bg(self, clock: ServerClock) -> Option<CurrentBg> {
        let current = self.current?;
        Some(CurrentBg {
            sgv_mgdl: current.sgv.filter(|&sgv| sgv > 0.0)?,
            delta_mgdl: current.delta,
            direction: current.direction,
            outside_sensor_range: current.outside_sensor_range,
            mills: clock.to_device(current.mills.unwrap_or(0), self.server_mills),
            status: current.status,
            stale_after_mills: self.stale_after_mills,
        })
    }
}

/// Reads the last-written glucose file and parses just `current` (None if the file is missing,
/// unreadable, or carries no current reading). Lets the UI show the latest value on launch,
/// before the first poll of the session completes.
pub fn read_current_from_file() -> Option<CurrentBg> {
    let path = crate::glucose_file::glucose_file_path();
    let bytes = std::fs::read(&path).ok()?;
    let written = std::fs::metadata(&path).and_then(|m| m.modified()).ok()?;
    serde_json::from_slice::<SummaryHead>(&bytes)
        .ok()?
        .into_current_bg(ServerClock::WrittenAt(epoch_millis(written)))
}

/// Fetches `GET /api/v4/summary` and writes the raw response to `file` if `still_linked` holds when it
/// arrives. Returns the parsed current reading for the tray icon (None if the summary carries no
/// `current`).
pub async fn poll_once(
    client: &reqwest::Client,
    server: &str,
    token: &str,
    file: &std::path::Path,
    still_linked: impl FnOnce() -> bool,
) -> Result<Option<CurrentBg>, String> {
    let server = server.trim_end_matches('/');
    let hours = SUMMARY_HOURS.to_string();
    let asked = epoch_millis(std::time::SystemTime::now());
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
    crate::glucose_file::write_while_linked(file, &body, still_linked)
        .map_err(|e| e.to_string())?;

    // Best-effort parse of just `current` for the tray icon; a parse miss never fails the write.
    let current = serde_json::from_slice::<SummaryHead>(&body)
        .ok()
        .and_then(|head| head.into_current_bg(ServerClock::AskedAt(asked)));
    Ok(current)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn current_status_reaches_the_readout_unchanged() {
        let head: SummaryHead =
            serde_json::from_str(r#"{"current":{"sgv":170,"mills":1,"status":"High"}}"#).unwrap();
        let bg = head.into_current_bg(ServerClock::AskedAt(1)).unwrap();

        assert_eq!(serde_json::to_value(&bg).unwrap()["status"], "High");
    }

    #[test]
    fn the_side_past_the_sensors_range_reaches_the_readout() {
        let head: SummaryHead = serde_json::from_str(
            r#"{"current":{"sgv":401,"mills":1,"outsideSensorRange":"Above"}}"#,
        )
        .unwrap();
        let bg = head.into_current_bg(ServerClock::AskedAt(1)).unwrap();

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
        let bg = head.into_current_bg(ServerClock::AskedAt(1)).unwrap();

        assert_eq!(
            serde_json::to_value(&bg).unwrap()["staleAfterMills"],
            720_000
        );
    }

    #[test]
    fn an_older_server_leaves_the_stale_age_and_the_change_unknown() {
        let head: SummaryHead =
            serde_json::from_str(r#"{"current":{"sgv":170,"mills":1}}"#).unwrap();
        let bg = head.into_current_bg(ServerClock::AskedAt(1)).unwrap();

        assert_eq!(bg.stale_after_mills, None);
        assert_eq!(bg.delta_mgdl, None);
    }

    #[test]
    fn no_current_reading_is_none() {
        let head: SummaryHead = serde_json::from_str(r#"{"staleAfterMills":720000}"#).unwrap();

        assert!(head.into_current_bg(ServerClock::AskedAt(1)).is_none());
    }

    const MINUTE: i64 = 60_000;
    /// The server's time in these tests.
    const SERVED: i64 = 1_800_000_000_000;

    /// The age the device gives a reading that is 5 minutes old by the server's clock.
    fn age_on_device(clock: ServerClock, device_now: i64) -> i64 {
        let json = format!(
            r#"{{"current":{{"sgv":120,"mills":{}}},"serverMills":{SERVED}}}"#,
            SERVED - 5 * MINUTE
        );
        let head: SummaryHead = serde_json::from_str(&json).unwrap();
        device_now - head.into_current_bg(clock).unwrap().mills
    }

    #[test]
    fn a_slow_or_fast_device_gives_a_polled_reading_the_servers_age() {
        for skew in [-10 * MINUTE, 0, 15 * MINUTE] {
            let device_now = SERVED + skew;

            assert_eq!(
                age_on_device(ServerClock::AskedAt(device_now), device_now),
                5 * MINUTE
            );
        }
    }

    #[test]
    fn a_reading_read_back_from_disk_never_looks_newer_than_it_is() {
        // Slow by 10 minutes when it wrote the file, and still so.
        let slow = SERVED - 10 * MINUTE;
        assert_eq!(
            age_on_device(ServerClock::WrittenAt(slow), slow),
            5 * MINUTE
        );

        // Fast by 15 minutes when it wrote the file, and set right since.
        let fast = SERVED + 15 * MINUTE;
        assert_eq!(
            age_on_device(ServerClock::WrittenAt(fast), SERVED),
            5 * MINUTE
        );
    }

    #[test]
    fn a_reading_read_back_on_a_device_that_is_still_fast_looks_older_until_a_poll() {
        let fast = SERVED + 15 * MINUTE;

        assert_eq!(
            age_on_device(ServerClock::WrittenAt(fast), fast),
            20 * MINUTE
        );
    }

    #[test]
    fn a_reading_without_a_time_or_a_server_time_keeps_what_it_has() {
        assert_eq!(ServerClock::AskedAt(5).to_device(0, Some(SERVED)), 0);
        assert_eq!(ServerClock::AskedAt(5).to_device(7, None), 7);
    }

    #[test]
    fn a_reading_without_a_value_is_none() {
        for sgv in ["0", "null"] {
            let json = format!(r#"{{"current":{{"sgv":{sgv},"mills":1,"status":"UrgentLow"}}}}"#);
            let head: SummaryHead = serde_json::from_str(&json).unwrap();

            assert!(head.into_current_bg(ServerClock::AskedAt(1)).is_none());
        }
    }

    /// Polls a server that answers with one summary. The link holds when the poll starts, and with
    /// `ends_meanwhile` ends once the server has the request.
    async fn poll(ends_meanwhile: bool) -> (Option<CurrentBg>, Option<Vec<u8>>) {
        use std::io::{Read, Write};
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::sync::Arc;
        const SUMMARY: &str = r#"{"current":{"sgv":120,"mills":1}}"#;

        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let linked = Arc::new(AtomicBool::new(true));
        let server_linked = linked.clone();
        let server = std::thread::spawn(move || {
            let (mut socket, _) = listener.accept().unwrap();
            let _ = socket.read(&mut [0u8; 4096]).unwrap();
            server_linked.store(!ends_meanwhile, Ordering::SeqCst);
            write!(
                socket,
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{SUMMARY}",
                SUMMARY.len()
            )
            .unwrap();
        });
        let client = reqwest::Client::builder().no_proxy().build().unwrap();
        let file = crate::glucose_file::tests::unused_path();

        let current = poll_once(&client, &url, "at", &file, || linked.load(Ordering::SeqCst))
            .await
            .unwrap();

        server.join().unwrap();
        let written = std::fs::read(&file).ok();
        let _ = std::fs::remove_dir_all(file.parent().unwrap());
        (current, written)
    }

    #[tokio::test]
    async fn a_poll_writes_the_summary_while_its_link_holds() {
        let (current, written) = poll(false).await;

        assert_eq!(current.unwrap().sgv_mgdl, 120.0);
        assert!(written.is_some());
    }

    #[tokio::test]
    async fn a_poll_that_ends_after_its_link_writes_nothing() {
        assert_eq!(poll(true).await.1, None);
    }
}
