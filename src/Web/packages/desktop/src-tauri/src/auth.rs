#![allow(dead_code)]

//! Durable OAuth auth for the companion's glucose poller.
//!
//! Ports the Windows 11 widget's `OAuthService` pattern (src/Widgets/.../OAuthService.cs):
//! RFC 7591 dynamic client registration, RFC 8628 device-authorization grant, refresh-token
//! rotation, and credential persistence to the Windows Credential Manager. Read-scoped, plus
//! `device.notify` (toast) and `device.actuate` (tray_flash) so the companion can register as a
//! notify- and tray-flash-capable actuation target.
//!
//! Separate from the CareLink link-code JWT in `main.rs`, which is a one-shot connect credential;
//! this module owns the long-lived credential the poll loop runs on.

use serde::{Deserialize, Serialize};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

const DEFAULT_SCOPES: &str =
    "glucose.read therapy.read devices.read alerts.read device.notify device.actuate";
const CLIENT_NAME: &str = "Nocturne Companion";
const SOFTWARE_ID: &str = "nocturne-companion";
const CLIENT_URI: &str = "https://github.com/nightscout/nocturne";
// The device flow never redirects, but RFC 7591 registration requires a redirect URI.
const REDIRECT_URI: &str = "com.nocturne.companion://oauth/callback";

const CRED_TARGET: &str = "Nocturne.Companion.OAuth";
const CRED_USER: &str = "default";

// Refresh this many seconds before the access token expires.
const REFRESH_SKEW_SECS: i64 = 60;

// Nothing waits for the answer to a revocation, so this only bounds how long one stays open.
const REVOKE_TIMEOUT: Duration = Duration::from_secs(if cfg!(test) { 1 } else { 10 });

static LINK: Link<Keyring> = Link::new(Keyring);

// Serialized as the Credential Manager secret.
#[derive(Serialize, Deserialize, Clone, Debug, PartialEq)]
struct StoredCreds {
    api_url: String,
    client_id: String,
    access_token: String,
    refresh_token: String,
    expires_at_unix: i64,
    scopes: Vec<String>,
}

// OAuth wire models — snake_case per RFC, matching the server's JsonPropertyName.
#[derive(Deserialize)]
struct RegisterResponse {
    client_id: String,
}

#[derive(Deserialize)]
struct DeviceAuthResponse {
    device_code: String,
    user_code: String,
    verification_uri: String,
    verification_uri_complete: Option<String>,
    expires_in: i64,
    interval: Option<i64>,
}

#[derive(Deserialize)]
struct TokenResponse {
    access_token: String,
    refresh_token: Option<String>,
    expires_in: i64,
    scope: Option<String>,
}

#[derive(Deserialize)]
struct OAuthError {
    error: String,
    error_description: Option<String>,
}

/// Why a token could not be produced. `NotLinked` is definitive — there is no usable credential
/// (never linked, or the refresh grant was rejected) and only a relink fixes it. `Transient` should
/// be retried with the same credential.
#[derive(Debug)]
pub enum TokenError {
    NotLinked(String),
    Transient(String),
}

impl std::fmt::Display for TokenError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            TokenError::NotLinked(m) | TokenError::Transient(m) => f.write_str(m),
        }
    }
}

/// Shown to the user to complete the device-authorization ceremony.
#[derive(Serialize, Clone)]
#[serde(rename_all = "camelCase")]
pub struct DeviceFlowInfo {
    pub user_code: String,
    pub verification_uri: String,
    pub verification_uri_complete: Option<String>,
    pub interval_secs: u64,
    pub expires_in_secs: i64,
}

/// Carries what `await_authorization` needs to poll the token endpoint.
pub struct PendingAuth {
    api_url: String,
    client_id: String,
    device_code: String,
    interval_secs: u64,
    deadline_unix: i64,
}

fn now_unix() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

/// Begins the device flow: registers a new client and requests a device
/// code. Returns the info to display plus a `PendingAuth` to hand to `await_authorization`.
pub async fn begin_device_flow(
    client: &reqwest::Client,
    api_url: &str,
) -> Result<(DeviceFlowInfo, PendingAuth), String> {
    let api_url = api_url.trim_end_matches('/').to_string();
    let client_id = register_client(client, &api_url).await?;

    let resp = crate::http::send(
        client
            .post(format!("{api_url}/api/oauth/device"))
            .form(&[("client_id", client_id.as_str()), ("scope", DEFAULT_SCOPES)]),
    )
    .await
    .map_err(|e| format!("Could not reach {api_url}: {}", crate::error_chain(&e)))?;

    if !resp.status().is_success() {
        return Err(format!(
            "Device authorization failed ({}).",
            oauth_error(resp).await
        ));
    }

    let body: DeviceAuthResponse = resp
        .json()
        .await
        .map_err(|e| format!("Unexpected device-authorization response: {e}"))?;

    let interval_secs = body.interval.unwrap_or(5).max(1) as u64;
    let info = DeviceFlowInfo {
        user_code: body.user_code,
        verification_uri: body.verification_uri,
        verification_uri_complete: body.verification_uri_complete,
        interval_secs,
        expires_in_secs: body.expires_in,
    };
    let pending = PendingAuth {
        api_url,
        client_id,
        device_code: body.device_code,
        interval_secs,
        deadline_unix: now_unix() + body.expires_in,
    };
    Ok((info, pending))
}

/// Polls the token endpoint until the user approves (or the code expires / is denied). On
/// success the access + refresh tokens are persisted to the Credential Manager.
pub async fn await_authorization(
    client: &reqwest::Client,
    pending: PendingAuth,
) -> Result<(), String> {
    let mut interval = pending.interval_secs;
    loop {
        if now_unix() >= pending.deadline_unix {
            return Err("The sign-in code expired before it was approved.".to_string());
        }
        tokio::time::sleep(Duration::from_secs(interval)).await;

        let resp = crate::http::send(
            client
                .post(format!("{}/api/oauth/token", pending.api_url))
                .form(&[
                    ("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
                    ("device_code", pending.device_code.as_str()),
                    ("client_id", pending.client_id.as_str()),
                ]),
        )
        .await
        .map_err(|e| format!("Could not reach the server: {}", crate::error_chain(&e)))?;

        if resp.status().is_success() {
            let token: TokenResponse = resp
                .json()
                .await
                .map_err(|e| format!("Unexpected token response: {e}"))?;
            let creds = StoredCreds {
                api_url: pending.api_url.clone(),
                client_id: pending.client_id.clone(),
                access_token: token.access_token,
                refresh_token: token.refresh_token.unwrap_or_default(),
                expires_at_unix: now_unix() + token.expires_in,
                scopes: token
                    .scope
                    .map(|s| s.split_whitespace().map(str::to_string).collect())
                    .unwrap_or_default(),
            };
            return LINK.adopt(client, creds);
        }

        // Non-2xx: interpret the standard device-flow error codes.
        match oauth_error_code(resp).await.as_str() {
            "authorization_pending" => {}
            "slow_down" => interval += 5,
            "access_denied" => return Err("The sign-in request was denied.".to_string()),
            "expired_token" => return Err("The sign-in code expired.".to_string()),
            other => return Err(format!("Sign-in failed ({other}).")),
        }
    }
}

/// Returns `(api_url, access_token)` for the poller, refreshing the access token first if it is
/// within `REFRESH_SKEW_SECS` of expiry. `TokenError::NotLinked` means there is no usable
/// credential (never linked, or the refresh grant was rejected — re-link needed);
/// `TokenError::Transient` means the refresh should be retried later.
pub async fn get_valid_token(client: &reqwest::Client) -> Result<(String, String), TokenError> {
    LINK.valid_token(client).await
}

trait SecretStore {
    fn read(&self) -> Result<Option<String>, String>;
    fn write(&self, secret: &str) -> Result<(), String>;
    fn delete(&self) -> Result<(), String>;
}

struct Link<S> {
    secrets: S,
    /// Serializes refreshes so concurrent callers (the poll loop and the realtime hub) can't fire two
    /// refresh_token grants at once and replay a rotating (single-use) refresh token, which would
    /// invalidate the newer one and force a re-link.
    refreshing: tokio::sync::Mutex<()>,
    /// Held for every change of the secret, and never across a request: an unlink runs on the main
    /// thread, so it cannot wait for `refreshing`.
    writing: std::sync::Mutex<()>,
}

impl<S: SecretStore> Link<S> {
    const fn new(secrets: S) -> Self {
        Self {
            secrets,
            refreshing: tokio::sync::Mutex::const_new(()),
            writing: std::sync::Mutex::new(()),
        }
    }

    fn lock_writes(&self) -> std::sync::MutexGuard<'_, ()> {
        self.writing.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn read(&self) -> Result<Option<StoredCreds>, String> {
        let secret = self.secrets.read()?;
        Ok(secret.and_then(|s| serde_json::from_str(&s).ok()))
    }

    fn write(&self, creds: &StoredCreds) -> Result<(), String> {
        let secret = serde_json::to_string(creds)
            .map_err(|e| format!("Could not serialize credentials: {e}"))?;
        self.secrets.write(&secret)
    }

    fn load(&self) -> Option<StoredCreds> {
        self.read().ok().flatten()
    }

    fn id(&self) -> Option<String> {
        self.load().map(|c| c.client_id)
    }

    /// Stores `creds` and returns the link it replaced.
    fn replace(&self, creds: &StoredCreds) -> Result<Option<EndedLink>, String> {
        let _writing = self.lock_writes();
        let ended = self.load();
        self.write(creds)?;
        Ok(ended.map(EndedLink))
    }

    /// Stores the credential of a new link, and has the one revoked that is held no longer: the one it
    /// replaced, or the new one when it cannot be stored.
    fn adopt(&self, client: &reqwest::Client, creds: StoredCreds) -> Result<(), String> {
        let (outcome, unwanted) = match self.replace(&creds) {
            Ok(replaced) => (Ok(()), replaced),
            Err(e) => (Err(e), Some(EndedLink(creds))),
        };
        if let Some(unwanted) = unwanted {
            unwanted.revoke_in_background(client);
        }
        outcome
    }

    /// Deletes the credential and returns the link that ended.
    fn clear(&self) -> Result<Option<EndedLink>, String> {
        let _writing = self.lock_writes();
        let ended = self.load();
        self.secrets.delete()?;
        Ok(ended.map(EndedLink))
    }

    async fn valid_token(&self, client: &reqwest::Client) -> Result<(String, String), TokenError> {
        let creds = self.load().ok_or_else(not_linked)?;
        if creds.is_fresh() {
            return Ok(creds.into_token());
        }

        // Another caller may already be refreshing, so take the lock and re-check before spending the
        // single-use refresh token.
        let _refreshing = self.refreshing.lock().await;

        let creds = self.load().ok_or_else(not_linked)?;
        if creds.is_fresh() {
            return Ok(creds.into_token());
        }
        if creds.refresh_token.is_empty() {
            return Err(TokenError::NotLinked(
                "Session expired and there is no refresh token; please link again.".to_string(),
            ));
        }

        let answer = request_refresh(client, &creds).await;
        let (outcome, unwanted) = self.settle_refresh(&creds, answer);
        if let Some(unwanted) = unwanted {
            unwanted.revoke_in_background(client);
        }
        outcome
    }

    /// Applies the answer to a refresh of `spent`, unless an unlink or a new link ended that
    /// credential during the request. The answer, a refusal included, then says nothing about what is
    /// stored now, and the tokens it brought are returned to be revoked.
    fn settle_refresh(
        &self,
        spent: &StoredCreds,
        answer: Result<StoredCreds, TokenError>,
    ) -> (Result<(String, String), TokenError>, Option<EndedLink>) {
        let _writing = self.lock_writes();
        let stored = match self.read() {
            Ok(stored) => stored,
            Err(e) => return (Err(TokenError::Transient(e)), None),
        };
        match stored {
            Some(stored) if stored == *spent => {
                let outcome = answer.and_then(|refreshed| {
                    self.write(&refreshed).map_err(TokenError::Transient)?;
                    Ok(refreshed.into_token())
                });
                (outcome, None)
            }
            stored => (
                stored.map(StoredCreds::into_token).ok_or_else(not_linked),
                answer.ok().map(EndedLink),
            ),
        }
    }
}

impl StoredCreds {
    fn is_fresh(&self) -> bool {
        now_unix() < self.expires_at_unix - REFRESH_SKEW_SECS
    }

    fn into_token(self) -> (String, String) {
        (self.api_url, self.access_token)
    }
}

/// A link this computer no longer holds, whose refresh token its server still accepts.
#[must_use = "the server accepts the refresh token until it is revoked"]
pub struct EndedLink(StoredCreds);

impl EndedLink {
    /// Asks the server to revoke the refresh token (RFC 7009), so that nothing can renew the access. An
    /// access token already given works until it expires. A failure is only logged: the credential is
    /// gone from this computer either way, and nothing is left to try again with.
    pub async fn revoke(self, client: &reqwest::Client) {
        if let Err(e) = self.request_revocation(client).await {
            eprintln!("unlink: the server did not revoke the refresh token: {e}");
        }
    }

    async fn request_revocation(self, client: &reqwest::Client) -> Result<(), String> {
        let Self(creds) = self;
        if creds.refresh_token.is_empty() {
            return Ok(());
        }
        let answer = crate::http::send(
            client
                .post(format!("{}/api/oauth/revoke", creds.api_url))
                .timeout(REVOKE_TIMEOUT)
                .form(&[
                    ("token", creds.refresh_token.as_str()),
                    ("token_type_hint", "refresh_token"),
                    ("client_id", creds.client_id.as_str()),
                ]),
        )
        .await
        .map_err(|e| crate::error_chain(&e))?;
        if answer.status().is_success() {
            Ok(())
        } else {
            Err(format!("HTTP {}", answer.status().as_u16()))
        }
    }

    /// [`Self::revoke`] without making the caller wait. Needs a tokio runtime, which the main thread
    /// does not have.
    fn revoke_in_background(self, client: &reqwest::Client) {
        let client = client.clone();
        tokio::spawn(async move { self.revoke(&client).await });
    }
}

fn not_linked() -> TokenError {
    TokenError::NotLinked("Not linked to a Nocturne server yet.".to_string())
}

/// Spends the refresh token of `creds` and returns the credential that takes its place.
async fn request_refresh(
    client: &reqwest::Client,
    creds: &StoredCreds,
) -> Result<StoredCreds, TokenError> {
    let resp = crate::http::send(
        client
            .post(format!("{}/api/oauth/token", creds.api_url))
            .form(&[
                ("grant_type", "refresh_token"),
                ("refresh_token", creds.refresh_token.as_str()),
                ("client_id", creds.client_id.as_str()),
            ]),
    )
    .await
    .map_err(|e| {
        TokenError::Transient(format!(
            "Could not reach {}: {}",
            creds.api_url,
            crate::error_chain(&e)
        ))
    })?;

    if !resp.status().is_success() {
        let status = resp.status().as_u16();
        return Err(match resp.json::<OAuthError>().await {
            // `invalid_grant` means the refresh token itself was rejected (revoked/expired): the
            // stored credential is dead. Any other error could be transient.
            Ok(e) if e.error == "invalid_grant" => TokenError::NotLinked(format!(
                "Token refresh was rejected ({}); please link again.",
                describe_oauth(&e)
            )),
            Ok(e) => {
                TokenError::Transient(format!("Token refresh failed ({}).", describe_oauth(&e)))
            }
            Err(_) => TokenError::Transient(format!("Token refresh failed (HTTP {status}).")),
        });
    }

    let token: TokenResponse = resp
        .json()
        .await
        .map_err(|e| TokenError::Transient(format!("Unexpected refresh response: {e}")))?;

    Ok(StoredCreds {
        api_url: creds.api_url.clone(),
        client_id: creds.client_id.clone(),
        access_token: token.access_token,
        // The refresh token rotates server-side; keep the old one if none is returned.
        refresh_token: token
            .refresh_token
            .unwrap_or_else(|| creds.refresh_token.clone()),
        expires_at_unix: now_unix() + token.expires_in,
        scopes: token
            .scope
            .map(|s| s.split_whitespace().map(str::to_string).collect())
            .unwrap_or_else(|| creds.scopes.clone()),
    })
}

pub fn is_linked() -> bool {
    LINK.load().is_some()
}

/// The scopes granted to the stored credential, if linked. Empty when the server did not echo a
/// `scope` on the token response (callers should treat that as unknown, not missing).
pub fn granted_scopes() -> Option<Vec<String>> {
    LINK.load().map(|c| c.scopes)
}

/// Extracts the `sub` (subject id) claim from a JWT access token without verifying its signature —
/// the token is our own, already trusted for the HTTP calls it authorizes. Splits on '.', base64url-
/// decodes the payload segment, and reads `sub`. Returns `None` if the token isn't a well-formed JWT
/// or has no string `sub`. Used to filter fan-out SignalR events (e.g. `device_notification`) to this
/// device's user in a multi-user tenant.
pub fn subject_from_token(token: &str) -> Option<String> {
    let payload_b64 = token.split('.').nth(1)?;
    let payload = base64url_decode(payload_b64)?;
    let json: serde_json::Value = serde_json::from_slice(&payload).ok()?;
    json.get("sub").and_then(|s| s.as_str()).map(str::to_string)
}

/// Decodes an unpadded base64url segment (JWT alphabet: `-`/`_`, no `=` padding). Returns `None` on
/// any invalid character or a truncated (length ≡ 1 mod 4) input.
fn base64url_decode(input: &str) -> Option<Vec<u8>> {
    fn val(c: u8) -> Option<u8> {
        match c {
            b'A'..=b'Z' => Some(c - b'A'),
            b'a'..=b'z' => Some(c - b'a' + 26),
            b'0'..=b'9' => Some(c - b'0' + 52),
            b'-' => Some(62),
            b'_' => Some(63),
            _ => None,
        }
    }

    let bytes = input.as_bytes();
    if bytes.len() % 4 == 1 {
        return None;
    }

    let mut out = Vec::with_capacity(bytes.len() / 4 * 3);
    for chunk in bytes.chunks(4) {
        let mut buf = [0u8; 4];
        let mut n = 0;
        for (i, &b) in chunk.iter().enumerate() {
            buf[i] = val(b)?;
            n += 1;
        }
        // n symbols -> n*6 bits -> (n*6)/8 whole bytes.
        let combined = (u32::from(buf[0]) << 18)
            | (u32::from(buf[1]) << 12)
            | (u32::from(buf[2]) << 6)
            | u32::from(buf[3]);
        if n >= 2 {
            out.push((combined >> 16) as u8);
        }
        if n >= 3 {
            out.push((combined >> 8) as u8);
        }
        if n >= 4 {
            out.push(combined as u8);
        }
    }
    Some(out)
}

/// The linked server's base URL, if any. The floating clock window uses it to build the public
/// clock URL (`{server}/clock/{id}`); returns `None` when the companion isn't linked yet.
pub fn server_url() -> Option<String> {
    LINK.load().map(|c| c.api_url)
}

/// Which link is stored: the client id, which every link registers anew. The access token changes
/// with each refresh, and the server address stays the same when a link to it is made again.
pub fn link_id() -> Option<String> {
    LINK.id()
}

/// Removes the stored credential (unlink) and returns the link that ended, to be revoked.
pub fn clear() -> Result<Option<EndedLink>, String> {
    LINK.clear()
}

/// RFC 7591 dynamic client registration. Every call issues a new `client_id`; the stored
/// credentials keep it for refresh.
async fn register_client(client: &reqwest::Client, api_url: &str) -> Result<String, String> {
    let resp = crate::http::send(
        client
            .post(format!("{api_url}/api/oauth/register"))
            // The server binds snake_case (ClientRegistrationRequest [JsonPropertyName]); the widget
            // only "looks" camelCase because its serializer applies SnakeCaseLower. Send snake_case.
            .json(&serde_json::json!({
                "client_name": CLIENT_NAME,
                "software_id": SOFTWARE_ID,
                "client_uri": CLIENT_URI,
                "redirect_uris": [REDIRECT_URI],
                "scope": DEFAULT_SCOPES,
            })),
    )
    .await
    .map_err(|e| format!("Could not reach {api_url}: {}", crate::error_chain(&e)))?;

    if !resp.status().is_success() {
        return Err(format!(
            "Client registration failed ({}).",
            oauth_error(resp).await
        ));
    }

    let body: RegisterResponse = resp
        .json()
        .await
        .map_err(|e| format!("Unexpected registration response: {e}"))?;
    Ok(body.client_id)
}

/// Best-effort extraction of an OAuth `error` code from a non-2xx response body.
async fn oauth_error_code(resp: reqwest::Response) -> String {
    match resp.json::<OAuthError>().await {
        Ok(e) => e.error,
        Err(_) => "unknown_error".to_string(),
    }
}

/// Human-readable error string (code + description when present) for messages.
async fn oauth_error(resp: reqwest::Response) -> String {
    let status = resp.status().as_u16();
    match resp.json::<OAuthError>().await {
        Ok(e) => describe_oauth(&e),
        Err(_) => format!("HTTP {status}"),
    }
}

/// `error: error_description` when a description is present, else just the code.
fn describe_oauth(e: &OAuthError) -> String {
    match &e.error_description {
        Some(d) => format!("{}: {d}", e.error),
        None => e.error.clone(),
    }
}

// --- Windows Credential Manager (via keyring) ------------------------------
fn keyring_entry() -> Result<keyring::Entry, String> {
    keyring::Entry::new(CRED_TARGET, CRED_USER)
        .map_err(|e| format!("Could not open the credential store: {e}"))
}

struct Keyring;

impl SecretStore for Keyring {
    fn read(&self) -> Result<Option<String>, String> {
        match keyring_entry()?.get_password() {
            Ok(secret) => Ok(Some(secret)),
            Err(keyring::Error::NoEntry) => Ok(None),
            Err(e) => Err(format!("Could not read stored credentials: {e}")),
        }
    }

    fn write(&self, secret: &str) -> Result<(), String> {
        keyring_entry()?
            .set_password(secret)
            .map_err(|e| format!("Could not save credentials: {e}"))
    }

    fn delete(&self) -> Result<(), String> {
        match keyring_entry()?.delete_credential() {
            Ok(()) => Ok(()),
            Err(keyring::Error::NoEntry) => Ok(()),
            Err(e) => Err(format!("Could not clear stored credentials: {e}")),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn stored_creds_round_trip() {
        let c = StoredCreds {
            api_url: "https://t.nocturne.run".into(),
            client_id: "abc".into(),
            access_token: "at".into(),
            refresh_token: "rt".into(),
            expires_at_unix: 1_750_000_000,
            scopes: vec!["glucose.read".into(), "therapy.read".into()],
        };
        let json = serde_json::to_string(&c).unwrap();
        let back: StoredCreds = serde_json::from_str(&json).unwrap();
        assert_eq!(c, back);
    }

    #[test]
    fn device_auth_response_parses_snake_case() {
        let json = r#"{
            "device_code":"DC","user_code":"WXYZ-1234",
            "verification_uri":"https://t.nocturne.run/device",
            "verification_uri_complete":"https://t.nocturne.run/device?code=WXYZ-1234",
            "expires_in":900,"interval":5,"extra":"ignored"
        }"#;
        let d: DeviceAuthResponse = serde_json::from_str(json).unwrap();
        assert_eq!(d.user_code, "WXYZ-1234");
        assert_eq!(d.interval, Some(5));
    }

    #[test]
    fn token_response_tolerates_missing_refresh_and_scope() {
        let json = r#"{"access_token":"AT","token_type":"Bearer","expires_in":3600}"#;
        let t: TokenResponse = serde_json::from_str(json).unwrap();
        assert_eq!(t.access_token, "AT");
        assert!(t.refresh_token.is_none());
    }

    #[test]
    fn subject_from_token_reads_sub_claim() {
        // header . payload({"sub":"user-42","name":"Rhys"}) . signature — signature not verified.
        let jwt = "eyJhbGciOiJIUzI1NiJ9\
                   .eyJzdWIiOiJ1c2VyLTQyIiwibmFtZSI6IlJoeXMifQ\
                   .c2lnbmF0dXJl";
        assert_eq!(subject_from_token(jwt).as_deref(), Some("user-42"));
    }

    #[test]
    fn subject_from_token_rejects_non_jwt() {
        assert!(subject_from_token("not-a-jwt").is_none());
        // Two segments but the payload has no `sub`.
        let no_sub = "eyJhbGciOiJIUzI1NiJ9.eyJuYW1lIjoiUmh5cyJ9";
        assert!(subject_from_token(no_sub).is_none());
    }

    #[test]
    fn base64url_decode_round_trips_and_rejects_bad_input() {
        // "Man" -> "TWFu" (no padding needed), 3 bytes.
        assert_eq!(base64url_decode("TWFu").unwrap(), b"Man");
        // "M" -> "TQ" (2 symbols -> 1 byte).
        assert_eq!(base64url_decode("TQ").unwrap(), b"M");
        // Length ≡ 1 mod 4 is impossible in valid base64.
        assert!(base64url_decode("TWF").is_some()); // 3 symbols -> 2 bytes, valid
        assert!(base64url_decode("A").is_none()); // 1 symbol, truncated
        assert!(base64url_decode("**").is_none()); // invalid chars
    }

    #[derive(Default)]
    struct Memory(std::sync::Mutex<Option<String>>);

    impl SecretStore for Memory {
        fn read(&self) -> Result<Option<String>, String> {
            Ok(self.0.lock().unwrap().clone())
        }

        fn write(&self, secret: &str) -> Result<(), String> {
            *self.0.lock().unwrap() = Some(secret.to_string());
            Ok(())
        }

        fn delete(&self) -> Result<(), String> {
            *self.0.lock().unwrap() = None;
            Ok(())
        }
    }

    const REFRESHED: (&str, &str) = (
        "200 OK",
        r#"{"access_token":"refreshed-at","refresh_token":"refreshed-rt","expires_in":3600}"#,
    );
    const REFUSED: (&str, &str) = ("400 Bad Request", r#"{"error":"invalid_grant"}"#);

    fn creds(api_url: &str, name: &str, expires_at_unix: i64) -> StoredCreds {
        StoredCreds {
            api_url: api_url.into(),
            client_id: format!("{name}-client"),
            access_token: format!("{name}-at"),
            refresh_token: format!("{name}-rt"),
            expires_at_unix,
            scopes: vec!["glucose.read".into()],
        }
    }

    const OLD_SERVER: &str = "https://old.example";
    const NEW_SERVER: &str = "https://new.example";

    fn new_link(api_url: &str) -> StoredCreds {
        creds(api_url, "new", now_unix() + 3600)
    }

    /// A server on this machine that takes requests one at a time until it is dropped.
    struct Server {
        url: String,
        requests: std::sync::mpsc::Receiver<String>,
        stop: std::sync::Arc<std::sync::atomic::AtomicBool>,
    }

    impl Drop for Server {
        fn drop(&mut self) {
            self.stop.store(true, std::sync::atomic::Ordering::SeqCst);
        }
    }

    impl Server {
        /// `answer` gets each request and returns its answer, or `None` to leave it without one.
        fn start(
            mut answer: impl FnMut(&str) -> Option<(&'static str, &'static str)> + Send + 'static,
        ) -> Self {
            use std::io::Write;

            let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
            listener.set_nonblocking(true).unwrap();
            let url = format!("http://{}", listener.local_addr().unwrap());
            let (sender, requests) = std::sync::mpsc::channel();
            let stop = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));

            let stopped = stop.clone();
            std::thread::spawn(move || {
                let mut unanswered = Vec::new();
                while !stopped.load(std::sync::atomic::Ordering::SeqCst) {
                    let Ok((mut socket, _)) = listener.accept() else {
                        std::thread::sleep(Duration::from_millis(5));
                        continue;
                    };
                    let request = read_request(&mut socket);
                    let answer = answer(&request);
                    let _ = sender.send(request);
                    let Some((status, body)) = answer else {
                        unanswered.push(socket);
                        continue;
                    };
                    let _ = write!(
                        socket,
                        "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                        body.len()
                    );
                }
            });
            Self {
                url,
                requests,
                stop,
            }
        }

        /// The next request, once the tasks in the background had the time to send it.
        async fn next_request(&self) -> String {
            for _ in 0..500 {
                if let Ok(request) = self.requests.try_recv() {
                    return request;
                }
                tokio::time::sleep(Duration::from_millis(10)).await;
            }
            panic!("no request arrived");
        }

        async fn expect_revocation_of(&self, name: &str) {
            let request = self.next_request().await;
            assert!(request.starts_with("POST /api/oauth/revoke "), "{request}");
            assert!(
                request.ends_with(&format!(
                    "token={name}-rt&token_type_hint=refresh_token&client_id=old-client"
                )),
                "{request}"
            );
        }

        async fn expect_no_request(&self) {
            tokio::time::sleep(Duration::from_millis(200)).await;
            assert_eq!(self.requests.try_recv().ok(), None);
        }
    }

    fn read_request(socket: &mut std::net::TcpStream) -> String {
        use std::io::Read;

        socket.set_nonblocking(false).unwrap();
        socket
            .set_read_timeout(Some(Duration::from_secs(10)))
            .unwrap();
        let mut request = Vec::new();
        let mut buf = [0u8; 1024];
        loop {
            let n = socket.read(&mut buf).unwrap();
            assert_ne!(n, 0, "the request ended early");
            request.extend_from_slice(&buf[..n]);
            let text = String::from_utf8_lossy(&request).to_ascii_lowercase();
            let Some((head, body)) = text.split_once("\r\n\r\n") else {
                continue;
            };
            let length = head
                .lines()
                .find_map(|line| line.strip_prefix("content-length: "))
                .map_or(0, |length| length.parse().unwrap());
            if body.len() >= length {
                return String::from_utf8(request).unwrap();
            }
        }
    }

    const REVOKED: Option<(&str, &str)> = Some(("200 OK", ""));

    fn client() -> reqwest::Client {
        crate::http::client().unwrap()
    }

    /// Asks a link whose access token has expired for a token. Its server runs `meanwhile` once it has
    /// the refresh request, then sends `answer`. Returns the outcome, what is stored after it, and the
    /// server, which then has the requests that followed.
    async fn refresh_while(
        answer: (&'static str, &'static str),
        meanwhile: impl FnOnce(&Link<Memory>) + Send + 'static,
    ) -> (
        Result<(String, String), TokenError>,
        Option<StoredCreds>,
        Server,
    ) {
        let link = std::sync::Arc::new(Link::new(Memory::default()));
        let server_link = link.clone();
        let mut meanwhile = Some(meanwhile);
        let server = Server::start(move |request| {
            if !request.contains("grant_type=refresh_token&refresh_token=old-rt") {
                return REVOKED;
            }
            meanwhile.take().expect("one refresh")(&server_link);
            Some(answer)
        });
        link.write(&creds(&server.url, "old", 0)).unwrap();

        let outcome = link.valid_token(&client()).await;
        server.next_request().await;
        (outcome, link.load(), server)
    }

    #[tokio::test]
    async fn only_a_success_counts_as_a_revocation() {
        for (status, revoked) in [
            ("200 OK", true),
            ("301 Moved Permanently", false),
            ("400 Bad Request", false),
        ] {
            let server = Server::start(move |_| Some((status, "")));

            let outcome = EndedLink(creds(&server.url, "old", 0))
                .request_revocation(&client())
                .await;

            assert_eq!(outcome.is_ok(), revoked, "{status}");
            server.expect_revocation_of("old").await;
        }
    }

    #[tokio::test]
    async fn a_refresh_replaces_the_credential_it_started_from() {
        let (outcome, stored, server) = refresh_while(REFRESHED, |_| {}).await;

        let stored = stored.unwrap();
        assert_eq!(stored.access_token, "refreshed-at");
        assert_eq!(stored.refresh_token, "refreshed-rt");
        assert_eq!(stored.client_id, "old-client");
        assert!(stored.is_fresh());
        assert_eq!(outcome.unwrap(), (stored.api_url, stored.access_token));
        server.expect_no_request().await;
    }

    #[tokio::test]
    async fn a_refused_refresh_of_the_stored_credential_is_not_linked() {
        let (outcome, stored, _) = refresh_while(REFUSED, |_| {}).await;

        assert!(matches!(outcome, Err(TokenError::NotLinked(_))));
        assert_eq!(stored.unwrap().access_token, "old-at");
    }

    #[tokio::test]
    async fn a_refresh_that_ends_after_an_unlink_stores_nothing_and_revokes_its_tokens() {
        let (outcome, stored, server) = refresh_while(REFRESHED, |link| {
            let _ended = link.clear().unwrap();
        })
        .await;

        assert!(matches!(outcome, Err(TokenError::NotLinked(_))));
        assert_eq!(stored, None);
        server.expect_revocation_of("refreshed").await;
    }

    #[tokio::test]
    async fn a_refresh_that_ends_after_a_new_link_returns_the_new_link() {
        for answer in [REFRESHED, REFUSED] {
            let (outcome, stored, server) = refresh_while(answer, |link| {
                let _ended = link.replace(&new_link(NEW_SERVER)).unwrap();
            })
            .await;

            assert_eq!(
                outcome.unwrap(),
                (NEW_SERVER.to_string(), "new-at".to_string())
            );
            assert_eq!(stored.unwrap().access_token, "new-at");
            if answer == REFRESHED {
                server.expect_revocation_of("refreshed").await;
            } else {
                server.expect_no_request().await;
            }
        }
    }

    #[tokio::test]
    async fn a_new_link_to_the_same_server_also_outlives_the_refresh_of_the_old_one() {
        let (outcome, stored, _) = refresh_while(REFRESHED, |link| {
            let server = link.load().unwrap().api_url;
            let _ended = link.replace(&new_link(&server)).unwrap();
        })
        .await;

        assert_eq!(outcome.unwrap().1, "new-at");
        assert_eq!(stored.unwrap().access_token, "new-at");
    }

    /// Holds up a read until another change has had time to run, if nothing makes that change wait.
    struct SlowRead {
        secrets: Memory,
        reading: std::sync::mpsc::SyncSender<()>,
    }

    impl SecretStore for SlowRead {
        fn read(&self) -> Result<Option<String>, String> {
            let secret = self.secrets.read();
            let _ = self.reading.try_send(());
            std::thread::sleep(Duration::from_millis(200));
            secret
        }

        fn write(&self, secret: &str) -> Result<(), String> {
            self.secrets.write(secret)
        }

        fn delete(&self) -> Result<(), String> {
            self.secrets.delete()
        }
    }

    /// Runs `change` between the check and the write of a refresh, if nothing makes it wait.
    fn stored_after_change_during_settle(
        change: impl FnOnce(&Link<SlowRead>),
    ) -> Option<StoredCreds> {
        let (reading, is_reading) = std::sync::mpsc::sync_channel(1);
        let link = Link::new(SlowRead {
            secrets: Memory::default(),
            reading,
        });
        let old = creds(OLD_SERVER, "old", 0);
        link.write(&old).unwrap();

        std::thread::scope(|scope| {
            let refreshed = creds(OLD_SERVER, "refreshed", now_unix() + 3600);
            scope.spawn(|| link.settle_refresh(&old, Ok(refreshed)));
            is_reading.recv_timeout(Duration::from_secs(10)).unwrap();
            change(&link);
        });
        link.load()
    }

    #[test]
    fn an_unlink_cannot_fall_between_the_check_and_the_write_of_a_refresh() {
        let stored = stored_after_change_during_settle(|link| {
            let _ended = link.clear().unwrap();
        });

        assert_eq!(stored, None);
    }

    #[test]
    fn a_new_link_cannot_fall_between_the_check_and_the_write_of_a_refresh() {
        let stored = stored_after_change_during_settle(|link| {
            let _ended = link.replace(&new_link(NEW_SERVER)).unwrap();
        });

        assert_eq!(stored.unwrap().access_token, "new-at");
    }

    fn linked(api_url: &str) -> Link<Memory> {
        let link = Link::new(Memory::default());
        link.write(&creds(api_url, "old", now_unix() + 3600))
            .unwrap();
        link
    }

    #[tokio::test]
    async fn an_unlink_deletes_the_credential_and_then_revokes_the_grant() {
        let server = Server::start(|_| REVOKED);
        let link = linked(&server.url);

        let ended = link.clear().unwrap().unwrap();
        assert_eq!(link.load(), None);
        server.expect_no_request().await;

        ended.revoke(&client()).await;
        server.expect_revocation_of("old").await;
    }

    #[tokio::test]
    async fn an_unlink_holds_with_a_server_that_does_not_answer_or_refuses() {
        for answer in [None, Some(("500 Internal Server Error", ""))] {
            let server = Server::start(move |_| answer);
            let link = linked(&server.url);

            let ended = link.clear().unwrap().unwrap();
            tokio::time::timeout(REVOKE_TIMEOUT * 3, ended.revoke(&client()))
                .await
                .expect("the revocation gives up");

            server.expect_revocation_of("old").await;
            assert_eq!(link.load(), None);
        }
    }

    #[test]
    fn a_link_keeps_its_id_through_a_refresh_and_a_new_link_to_the_same_server_has_another() {
        let link = linked(OLD_SERVER);
        let id = link.id();
        assert!(id.is_some());

        let old = link.load().unwrap();
        let refreshed = StoredCreds {
            access_token: "refreshed-at".into(),
            ..old.clone()
        };
        link.settle_refresh(&old, Ok(refreshed)).0.unwrap();
        assert_eq!(link.id(), id);

        let _ended = link.replace(&new_link(OLD_SERVER)).unwrap();
        assert!(link.id().is_some());
        assert_ne!(link.id(), id);
    }

    #[test]
    fn an_unlink_without_a_link_ends_nothing() {
        assert!(Link::new(Memory::default()).clear().unwrap().is_none());
    }

    #[tokio::test]
    async fn a_credential_without_a_refresh_token_is_not_sent() {
        let server = Server::start(|_| REVOKED);
        let mut held = creds(&server.url, "old", 0);
        held.refresh_token.clear();

        EndedLink(held).revoke(&client()).await;

        server.expect_no_request().await;
    }

    #[tokio::test]
    async fn a_new_link_revokes_the_one_it_replaces() {
        let server = Server::start(|_| REVOKED);
        let link = linked(&server.url);

        link.adopt(&client(), new_link(NEW_SERVER)).unwrap();

        assert_eq!(link.load().unwrap().access_token, "new-at");
        server.expect_revocation_of("old").await;
    }

    #[tokio::test]
    async fn a_new_link_does_not_wait_for_the_server_of_the_old_one() {
        let server = Server::start(|_| None);
        let link = linked(&server.url);

        link.adopt(&client(), new_link(NEW_SERVER)).unwrap();

        assert_eq!(link.load().unwrap().access_token, "new-at");
        assert!(
            server.requests.try_recv().is_err(),
            "the link holds before the old server is asked"
        );
        server.expect_revocation_of("old").await;
    }

    /// Reads and deletes, and refuses every write.
    struct ReadOnly(Memory);

    impl SecretStore for ReadOnly {
        fn read(&self) -> Result<Option<String>, String> {
            self.0.read()
        }

        fn write(&self, _secret: &str) -> Result<(), String> {
            Err("the store is full".into())
        }

        fn delete(&self) -> Result<(), String> {
            self.0.delete()
        }
    }

    fn read_only(stored: &StoredCreds) -> Link<ReadOnly> {
        let memory = Memory::default();
        memory
            .write(&serde_json::to_string(stored).unwrap())
            .unwrap();
        Link::new(ReadOnly(memory))
    }

    #[tokio::test]
    async fn a_new_link_that_cannot_be_stored_is_revoked_and_the_old_one_stays() {
        let server = Server::start(|_| REVOKED);
        let link = read_only(&creds(OLD_SERVER, "kept", now_unix() + 3600));

        let unstored = creds(&server.url, "old", now_unix() + 3600);
        assert!(link.adopt(&client(), unstored).is_err());

        server.expect_revocation_of("old").await;
        assert_eq!(link.load().unwrap().access_token, "kept-at");
    }

    #[test]
    fn a_refresh_that_cannot_be_stored_does_not_end_the_link() {
        let old = creds(OLD_SERVER, "old", 0);
        let refreshed = creds(OLD_SERVER, "refreshed", now_unix() + 3600);

        let (outcome, unwanted) = read_only(&old).settle_refresh(&old, Ok(refreshed));

        assert!(matches!(outcome, Err(TokenError::Transient(_))));
        assert!(unwanted.is_none());
    }
}
