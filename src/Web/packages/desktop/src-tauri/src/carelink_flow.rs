//! The steps of a CareLink sign-in that follow the login window: the code goes to the linked server,
//! and then the user's answer whether the site uses the account. The server names the flow by its
//! state, which stays in the session until no step is left.

use crate::{http_client, CommandError, CommandResult, SessionState};
use serde::{de::DeserializeOwned, Deserialize, Serialize};

#[derive(Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CompleteResponse {
    success: bool,
    /// Absent from a server older than the confirmation, which stores the account at once.
    #[serde(default)]
    confirmation_required: bool,
    username: Option<String>,
    country: Option<String>,
}

#[derive(Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ConfirmResponse {
    connected: bool,
    username: Option<String>,
}

/// Relays the captured code to the server, which exchanges it (PKCE) and names the account. The flow
/// stays for `confirm` when the server waits for a confirmation.
pub async fn complete(session: &SessionState, code: String) -> CommandResult<CompleteResponse> {
    let body: CompleteResponse =
        post_step(session, "complete", serde_json::json!({ "code": code })).await?;
    if !body.confirmation_required {
        end(session);
    }
    Ok(body)
}

/// Relays whether the linked site uses the account that signed in. `username` is the name the user
/// typed when the server could not read it. A failed answer keeps the flow, so it can be sent again.
pub async fn confirm(
    session: &SessionState,
    use_account: bool,
    username: Option<String>,
) -> CommandResult<ConfirmResponse> {
    let answer = serde_json::json!({ "useAccount": use_account, "username": username });
    let body: ConfirmResponse = post_step(session, "confirm", answer).await?;
    end(session);
    Ok(body)
}

fn end(session: &SessionState) {
    session.lock().unwrap().flow_state = None;
}

async fn post_step<T: DeserializeOwned>(
    session: &SessionState,
    step: &str,
    mut body: serde_json::Value,
) -> CommandResult<T> {
    let (server_url, token, flow_state) = {
        let session = session.lock().unwrap();
        match (&session.server_url, &session.token, &session.flow_state) {
            (Some(s), Some(t), Some(f)) => (s.clone(), t.clone(), f.clone()),
            _ => return Err(CommandError::new("No sign-in in progress.")),
        }
    };
    body["state"] = flow_state.into();

    let response = crate::http::send(
        http_client()?
            .post(format!(
                "{server_url}/api/v4/connectors/carelink/connect/{step}"
            ))
            .bearer_auth(&token)
            .json(&body),
    )
    .await
    .map_err(|e| CommandError::new(format!("Could not reach {server_url}: {e}")))?;

    let status = response.status().as_u16();
    if !response.status().is_success() {
        return Err(CommandError::http(
            status,
            format!("The server rejected the sign-in (HTTP {status})."),
        ));
    }

    response
        .json()
        .await
        .map_err(|e| CommandError::new(format!("Unexpected response from the server: {e}")))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::Session;
    use std::io::{Read, Write};
    use std::net::TcpListener;
    use std::thread::JoinHandle;

    /// A server that gives one answer, and hands back the request it got.
    fn answering(status: &str, body: &str) -> (String, JoinHandle<String>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let answer = format!(
            "HTTP/1.1 {status}\r\ncontent-type: application/json\r\ncontent-length: {}\r\nconnection: close\r\n\r\n{body}",
            body.len()
        );
        let server = std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let mut request = String::new();
            let mut buffer = [0; 4096];
            while !is_whole(&request) {
                let read = stream.read(&mut buffer).unwrap();
                assert_ne!(read, 0, "the request ended early: {request}");
                request.push_str(std::str::from_utf8(&buffer[..read]).unwrap());
            }
            stream.write_all(answer.as_bytes()).unwrap();
            request
        });
        (url, server)
    }

    fn is_whole(request: &str) -> bool {
        let Some((head, body)) = request.split_once("\r\n\r\n") else {
            return false;
        };
        let length = head
            .lines()
            .filter_map(|line| line.split_once(':'))
            .find(|(name, _)| name.eq_ignore_ascii_case("content-length"))
            .map_or(0, |(_, value)| value.trim().parse().unwrap());
        body.len() >= length
    }

    fn sent(request: &str) -> serde_json::Value {
        serde_json::from_str(request.split_once("\r\n\r\n").unwrap().1).unwrap()
    }

    fn signing_in(server_url: String) -> SessionState {
        SessionState::new(Session {
            server_url: Some(server_url),
            token: Some("link-token".into()),
            flow_state: Some("the-state".into()),
            pending: None,
        })
    }

    fn in_progress(session: &SessionState) -> bool {
        session.lock().unwrap().flow_state.is_some()
    }

    #[tokio::test]
    async fn a_server_that_asks_for_a_confirmation_keeps_the_flow() {
        let (url, server) = answering(
            "200 OK",
            r#"{"success":false,"confirmationRequired":true,"username":"sam","country":"US"}"#,
        );
        let session = signing_in(url);

        let answer = complete(&session, "the-code".into()).await.unwrap();

        assert!(answer.confirmation_required && !answer.success);
        assert_eq!(answer.username.as_deref(), Some("sam"));
        assert!(in_progress(&session));
        let request = server.join().unwrap();
        assert!(request.starts_with("POST /api/v4/connectors/carelink/connect/complete "));
        assert!(request
            .to_lowercase()
            .contains("authorization: bearer link-token"));
        assert_eq!(
            sent(&request),
            serde_json::json!({ "code": "the-code", "state": "the-state" })
        );
    }

    #[tokio::test]
    async fn an_older_server_stored_the_account_and_ends_the_flow() {
        let (url, _server) = answering("200 OK", r#"{"success":true,"username":"sam"}"#);
        let session = signing_in(url);

        let answer = complete(&session, "the-code".into()).await.unwrap();

        assert!(answer.success && !answer.confirmation_required);
        assert!(!in_progress(&session));
    }

    #[tokio::test]
    async fn an_answer_names_the_flow_and_ends_it() {
        for (use_account, username) in [(true, Some("sam".to_string())), (false, None)] {
            let (url, server) = answering("200 OK", &format!(r#"{{"connected":{use_account}}}"#));
            let session = signing_in(url);

            let answer = confirm(&session, use_account, username.clone())
                .await
                .unwrap();

            assert_eq!(answer.connected, use_account);
            assert!(!in_progress(&session));
            let request = server.join().unwrap();
            assert!(request.starts_with("POST /api/v4/connectors/carelink/connect/confirm "));
            assert_eq!(
                sent(&request),
                serde_json::json!({ "useAccount": use_account, "username": username, "state": "the-state" })
            );
        }
    }

    /// The window tells an expired link code (401) and an expired sign-in (400) from a failure that a
    /// second Yes can answer.
    #[tokio::test]
    async fn a_refused_answer_gives_its_status_and_keeps_the_flow() {
        for (line, status) in [
            ("400 Bad Request", 400),
            ("401 Unauthorized", 401),
            ("500 Internal Server Error", 500),
        ] {
            let (url, _server) = answering(line, "{}");
            let session = signing_in(url);

            let error = confirm(&session, true, None).await.unwrap_err();

            assert_eq!(error.status, Some(status));
            assert!(in_progress(&session));
        }
    }

    #[tokio::test]
    async fn an_unreadable_answer_and_an_unreachable_server_have_no_status() {
        let (url, _server) = answering("200 OK", "not json");
        let closed = TcpListener::bind("127.0.0.1:0").unwrap().local_addr();

        for url in [url, format!("http://{}", closed.unwrap())] {
            let session = signing_in(url);

            let error = confirm(&session, true, None).await.unwrap_err();

            assert_eq!(error.status, None);
            assert!(in_progress(&session));
        }
    }

    #[tokio::test]
    async fn no_step_is_sent_without_a_sign_in_in_progress() {
        let session = signing_in("http://127.0.0.1:1".into());
        end(&session);

        let error = complete(&session, "the-code".into()).await.unwrap_err();

        assert_eq!(error.message, "No sign-in in progress.");
    }
}
