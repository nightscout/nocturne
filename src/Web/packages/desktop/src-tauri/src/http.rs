//! The app's HTTP client, and the one way to send with it. Clippy refuses the others (`clippy.toml`).

use reqwest::{RequestBuilder, Response, StatusCode, Url};

/// Builds the app's HTTP client. Invalid certs are accepted in debug builds only — local dev runs
/// behind the Aspire gateway's self-signed certificate.
#[allow(clippy::disallowed_methods)]
pub fn client() -> Result<reqwest::Client, String> {
    reqwest::Client::builder()
        .danger_accept_invalid_certs(cfg!(debug_assertions))
        // Trust the OS certificate store in addition to the bundled roots, so release builds
        // behind TLS-intercepting antivirus/VPN/proxies (which curl and browsers accept via the
        // Windows store) don't fail every request with an opaque transport error.
        .tls_built_in_native_certs(true)
        .redirect(reqwest::redirect::Policy::none())
        // Bound each request so a stalled connect (dead network, dropped route, TLS hang)
        // fails fast and lets the 60s poll loop retry, rather than parking on the OS SYN
        // timeout.
        .connect_timeout(std::time::Duration::from_secs(10))
        .timeout(std::time::Duration::from_secs(30))
        .build()
        .map_err(|e| format!("could not create HTTP client: {e}"))
}

/// Sends `request` and follows no redirect, since that would send its token or code on to a server
/// that did not issue it, with one exception: a 307 or 308 from http to https on the same host, which
/// is how a proxy answers a server address that was saved with http. The request is then sent there
/// once, with its body and its token. Any other redirect is returned as the response. The Windows
/// widget has the same rule in `OAuthHttpClient`.
///
/// A redirect policy of reqwest cannot make the exception: it drops the token when the port changes.
#[allow(clippy::disallowed_methods)]
pub async fn send(request: RequestBuilder) -> reqwest::Result<Response> {
    let (client, request) = request.build_split();
    let request = request?;
    let again = request.try_clone();
    let response = client.execute(request).await?;
    match (https_upgrade_of(&response), again) {
        (Some(upgraded), Some(mut again)) => {
            *again.url_mut() = upgraded;
            client.execute(again).await
        }
        _ => Ok(response),
    }
}

fn https_upgrade_of(response: &Response) -> Option<Url> {
    if !matches!(
        response.status(),
        StatusCode::TEMPORARY_REDIRECT | StatusCode::PERMANENT_REDIRECT
    ) {
        return None;
    }
    let asked = response.url();
    let location = response.headers().get(reqwest::header::LOCATION)?;
    let target = Url::parse(location.to_str().ok()?).ok()?;
    (asked.scheme() == "http"
        && target.scheme() == "https"
        && asked.host_str() == target.host_str())
    .then_some(target)
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::io::{Read, Write};
    use std::net::TcpListener;
    use std::sync::{mpsc, Arc};
    use std::time::Duration;
    use tokio_rustls::rustls;

    /// A server that hands back every request it gets, and sends one answer to all of them.
    pub(crate) struct Server {
        pub url: String,
        requests: mpsc::Receiver<String>,
    }

    impl Server {
        pub fn http(answer: String) -> Self {
            Self::start("http", answer, |socket| Box::new(socket))
        }

        /// Has a certificate that only a debug build accepts.
        pub fn https(answer: String) -> Self {
            let config = self_signed();
            Self::start("https", answer, move |socket| {
                let session = rustls::ServerConnection::new(config.clone()).unwrap();
                Box::new(rustls::StreamOwned::new(session, socket))
            })
        }

        fn start(
            scheme: &str,
            answer: String,
            wrap: impl Fn(std::net::TcpStream) -> Box<dyn ReadWrite> + Send + 'static,
        ) -> Self {
            let listener = TcpListener::bind("127.0.0.1:0").unwrap();
            let url = format!("{scheme}://{}", listener.local_addr().unwrap());
            let (sender, requests) = mpsc::channel();
            std::thread::spawn(move || {
                for socket in listener.incoming() {
                    let socket = socket.unwrap();
                    socket
                        .set_read_timeout(Some(Duration::from_secs(10)))
                        .unwrap();
                    let mut stream = wrap(socket);
                    let _ = sender.send(read_request(&mut stream));
                    let _ = stream.write_all(answer.as_bytes());
                    let _ = stream.flush();
                }
            });
            Self { url, requests }
        }

        /// The requests so far. Each one is noted before it is answered.
        pub fn requests(&self) -> Vec<String> {
            self.requests.try_iter().collect()
        }
    }

    pub(crate) fn self_signed() -> Arc<rustls::ServerConfig> {
        let signed = rcgen::generate_simple_self_signed(["127.0.0.1".to_string()]).unwrap();
        let config = rustls::ServerConfig::builder_with_provider(Arc::new(
            rustls::crypto::ring::default_provider(),
        ))
        .with_safe_default_protocol_versions()
        .unwrap()
        .with_no_client_auth()
        .with_single_cert(
            vec![signed.cert.der().clone()],
            rustls::pki_types::PrivateKeyDer::try_from(signed.signing_key.serialize_der()).unwrap(),
        )
        .unwrap();
        Arc::new(config)
    }

    trait ReadWrite: Read + Write {}
    impl<T: Read + Write> ReadWrite for T {}

    fn read_request(stream: &mut impl Read) -> String {
        let mut request = String::new();
        let mut buffer = [0; 4096];
        loop {
            let Ok(read @ 1..) = stream.read(&mut buffer) else {
                return format!("broken off: {request}");
            };
            request.push_str(std::str::from_utf8(&buffer[..read]).unwrap());
            let Some((head, body)) = request.split_once("\r\n\r\n") else {
                continue;
            };
            let length = head
                .to_ascii_lowercase()
                .lines()
                .find_map(|line| line.strip_prefix("content-length: ")?.parse().ok())
                .unwrap_or(0);
            if body.len() >= length {
                return request;
            }
        }
    }

    pub(crate) fn ok(body: &str) -> String {
        format!(
            "HTTP/1.1 200 OK\r\ncontent-type: application/json\r\ncontent-length: {}\r\nconnection: close\r\n\r\n{body}",
            body.len()
        )
    }

    pub(crate) fn redirect(status: u16, location: &str) -> String {
        format!("HTTP/1.1 {status} Moved\r\nlocation: {location}\r\ncontent-length: 0\r\nconnection: close\r\n\r\n")
    }

    /// Sends a refresh token in a form and an access token in a header to `server`.
    async fn send_secrets(server: &Server) -> Response {
        let request = client()
            .unwrap()
            .post(format!("{}/api/oauth/token", server.url))
            .bearer_auth("the-at")
            .form(&[("refresh_token", "the-rt")]);
        send(request).await.unwrap()
    }

    fn has_the_secrets(request: &str) -> bool {
        request
            .to_ascii_lowercase()
            .contains("\r\nauthorization: bearer the-at\r\n")
            && request.ends_with("\r\n\r\nrefresh_token=the-rt")
    }

    #[tokio::test]
    async fn a_redirect_from_http_to_https_on_the_same_host_is_followed_with_the_secrets() {
        for status in [307, 308] {
            let secure = Server::https(ok("{}"));
            let plain = Server::http(redirect(status, &format!("{}/moved?a=b", secure.url)));

            let response = send_secrets(&plain).await;

            assert_eq!(response.status(), StatusCode::OK);
            assert_eq!(response.url().as_str(), format!("{}/moved?a=b", secure.url));
            assert_eq!(plain.requests().len(), 1);
            let received = secure.requests();
            assert_eq!(received.len(), 1);
            assert!(received[0].starts_with("POST /moved?a=b "), "{received:?}");
            assert!(has_the_secrets(&received[0]), "{received:?}");
        }
    }

    /// `localhost` and `127.0.0.1` are one computer here, and two hosts to the rule.
    #[tokio::test]
    async fn a_redirect_to_another_host_gets_nothing() {
        for status in [301, 302, 303, 307, 308] {
            for other in [Server::https(ok("{}")), Server::http(ok("{}"))] {
                let elsewhere = other.url.replace("127.0.0.1", "localhost");
                let server = Server::http(redirect(status, &elsewhere));

                let response = send_secrets(&server).await;

                assert_eq!(response.status().as_u16(), status);
                assert_eq!(other.requests(), Vec::<String>::new());
            }
        }
    }

    #[tokio::test]
    async fn a_redirect_on_the_same_host_that_is_no_upgrade_to_https_gets_nothing() {
        let plain = Server::http(ok("{}"));
        let secure = Server::https(ok("{}"));
        let servers = [
            Server::http(redirect(307, &plain.url)),
            Server::https(redirect(307, &plain.url)),
            Server::https(redirect(307, &secure.url)),
            Server::http(redirect(301, &secure.url)),
            Server::http(redirect(302, &secure.url)),
            Server::http(redirect(303, &secure.url)),
            Server::http(redirect(308, "/elsewhere")),
        ];
        for server in servers {
            let response = send_secrets(&server).await;

            assert!(response.status().is_redirection());
            assert_eq!(server.requests().len(), 1);
        }
        assert_eq!(plain.requests(), Vec::<String>::new());
        assert_eq!(secure.requests(), Vec::<String>::new());
    }

    #[tokio::test]
    async fn only_one_redirect_is_followed() {
        let end = Server::https(ok("{}"));
        let secure = Server::https(redirect(308, &end.url));
        let plain = Server::http(redirect(308, &secure.url));

        let response = send_secrets(&plain).await;

        assert_eq!(response.status(), StatusCode::PERMANENT_REDIRECT);
        assert_eq!(secure.requests().len(), 1);
        assert_eq!(end.requests(), Vec::<String>::new());
    }
}
