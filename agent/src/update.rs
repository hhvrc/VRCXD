//! The agent updating itself from its server. The original's `Dotnet/Update.cs` fetched a release
//! from GitHub, checked its SHA-256 and swapped the AppImage for it by way of `<file>.old`; here the
//! server carries the agents built with it (publish.yml bakes them into the API image) and the agent
//! follows the server's version, down as well as up, so a server rolled back takes its agents with
//! it. The server is not trusted with the binary: CI signs each build with an ed25519 key, the agent
//! carries the public key from its own build (`VRCXD_AGENT_UPDATE_KEY`), and a build with no key,
//! which is every local one, never updates. Nothing is swapped while VRChat runs.

use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::Duration;

use base64::Engine as _;
use serde::Deserialize;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};
use tokio::sync::watch;
use tracing::{info, warn};

use crate::config::Config;
use crate::game::GameStatus;

/// The base64 ed25519 public key release builds are made with; unset in every other build.
pub const PUBLIC_KEY: Option<&str> = option_env!("VRCXD_AGENT_UPDATE_KEY");
pub const VERSION: &str = env!("CARGO_PKG_VERSION");

/// After a failed update, how long before the same version is tried again (a new server version
/// is tried at once).
const RETRY_AFTER_FAILURE: Duration = Duration::from_secs(60 * 60);
/// A swapped-out binary is still running for a moment after the new one starts.
const LEFTOVER_DELAY: Duration = Duration::from_secs(30);
const MAX_MANIFEST: usize = 64 * 1024;
const MAX_BINARY: usize = 128 * 1024 * 1024;
const REQUEST_TIMEOUT: Duration = Duration::from_secs(10 * 60);

/// The platform names the server keys its builds by (`AgentUpdates.Files`).
pub fn platform() -> Option<&'static str> {
    match (std::env::consts::OS, std::env::consts::ARCH) {
        ("windows", "x86_64") => Some("windows-x64"),
        ("linux", "x86_64") => Some("linux-x64"),
        _ => None,
    }
}

#[derive(Debug, Clone, Deserialize, PartialEq, Eq)]
pub struct Manifest {
    pub version: String,
    #[serde(default)]
    pub platforms: std::collections::HashMap<String, Build>,
}

#[derive(Debug, Clone, Deserialize, PartialEq, Eq)]
pub struct Build {
    pub file: String,
    pub sha256: String,
    pub signature: String,
}

/// Whether to update now, and if not, why not.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Decision {
    Update,
    UpToDate,
    /// Built without the update key: a local or CI test build, which never updates.
    DevBuild,
    Disabled,
    /// Waits for VRChat to close.
    GameRunning,
}

/// `offered` is the server's version, `has_key` whether this build carries the update key.
pub fn decide(own: &str, offered: &str, has_key: bool, enabled: bool, game_running: bool) -> Decision {
    if !has_key {
        Decision::DevBuild
    } else if !enabled {
        Decision::Disabled
    } else if offered.is_empty() || normalize(offered) == normalize(own) {
        Decision::UpToDate
    } else if game_running {
        Decision::GameRunning
    } else {
        Decision::Update
    }
}

/// A version without build metadata (`2.1.0+abc123`), as the server's reads.
pub fn normalize(version: &str) -> &str {
    version.split('+').next().unwrap_or_default().trim()
}

/// Whether the binary in place already is this build. One that was put on offer under another version
/// than it was built with would otherwise be downloaded, put in place and started without end.
fn already_in_place(exe: &Path, build: &Build) -> bool {
    std::fs::read(exe).is_ok_and(|bytes| sha256_hex(&bytes).eq_ignore_ascii_case(build.sha256.trim()))
}

/// What CI signs for one build (`AgentUpdates.Statement` on the server, `sign-update.sh`): a
/// signature holds only for that version, platform and file, so a server cannot hand a Linux build
/// to Windows or pass one version off as another.
pub fn statement(version: &str, platform: &str, sha256: &str) -> String {
    format!("vrcxd-agent-update\n{version}\n{platform}\n{sha256}\n")
}

pub fn sha256_hex(bytes: &[u8]) -> String {
    ring::digest::digest(&ring::digest::SHA256, bytes).as_ref().iter().map(|b| format!("{b:02x}")).collect()
}

/// Checks a downloaded build against the manifest's hash and the signature over its statement.
pub fn verify(public_key: &str, version: &str, platform: &str, build: &Build, bytes: &[u8]) -> Result<(), String> {
    let b64 = base64::engine::general_purpose::STANDARD;
    let key = b64.decode(public_key.trim()).map_err(|e| format!("the update key is not base64: {e}"))?;
    let signature = b64.decode(build.signature.trim()).map_err(|e| format!("the signature is not base64: {e}"))?;
    let sha256 = sha256_hex(bytes);
    if !sha256.eq_ignore_ascii_case(build.sha256.trim()) {
        return Err(format!("the download's SHA-256 is {sha256}, the server said {}", build.sha256));
    }
    ring::signature::UnparsedPublicKey::new(&ring::signature::ED25519, key)
        .verify(statement(version, platform, &sha256).as_bytes(), &signature)
        .map_err(|_| "the signature does not verify".to_owned())
}

fn sibling(exe: &Path, suffix: &str) -> PathBuf {
    let mut name = exe.file_name().unwrap_or_default().to_os_string();
    name.push(suffix);
    exe.with_file_name(name)
}

/// Where the running binary goes when it is swapped out.
pub fn old_path(exe: &Path) -> PathBuf {
    sibling(exe, ".old")
}

/// Puts `bytes` in place of `exe`. A running exe cannot be overwritten on Windows but can be
/// renamed, so it moves aside to `<exe>.old` (deleted on the next start, `remove_leftover`) and the
/// new file, written beside it first, takes its name. Any failure leaves `exe` as it was.
pub fn swap(exe: &Path, bytes: &[u8]) -> std::io::Result<()> {
    let new = sibling(exe, ".new");
    let old = old_path(exe);
    std::fs::write(&new, bytes)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let mode = std::fs::metadata(exe).map(|m| m.permissions().mode()).unwrap_or(0o755) | 0o111;
        std::fs::set_permissions(&new, std::fs::Permissions::from_mode(mode))?;
    }
    let undo_new = |e: std::io::Error| {
        let _ = std::fs::remove_file(&new);
        e
    };
    if old.exists() {
        std::fs::remove_file(&old).map_err(undo_new)?;
    }
    std::fs::rename(exe, &old).map_err(undo_new)?;
    if let Err(e) = std::fs::rename(&new, exe) {
        let _ = std::fs::rename(&old, exe);
        return Err(undo_new(e));
    }
    Ok(())
}

/// Deletes what the last update left: the old binary and a half-written new one.
pub fn remove_leftover(exe: &Path) {
    for path in [old_path(exe), sibling(exe, ".new")] {
        if path.exists() {
            match std::fs::remove_file(&path) {
                Ok(()) => info!("removed {} left by the last update", path.display()),
                Err(e) => warn!("could not remove {}: {e}", path.display()),
            }
        }
    }
}

/// Runs for as long as the agent does, and returns once a new binary is in place: the agent then
/// stops and starts it (`main::restart`). `server_version` is what the server's hello said, so a
/// server restarted on a new version, which drops the connection, is seen on the reconnect.
pub async fn run(exe: PathBuf, mut server_version: watch::Receiver<String>, mut game: watch::Receiver<GameStatus>) {
    let leftover = exe.clone();
    tokio::spawn(async move {
        tokio::time::sleep(LEFTOVER_DELAY).await;
        tokio::task::spawn_blocking(move || remove_leftover(&leftover));
    });
    if PUBLIC_KEY.is_none() {
        log_decision(Decision::DevBuild, "");
        return std::future::pending().await;
    }
    let Some(platform) = platform() else {
        info!("no agent builds for this platform, so no updates");
        return std::future::pending().await;
    };
    let mut last: Option<(Decision, String)> = None;
    // A server version not to try again: until the instant after a failure, or for as long as the
    // server stays on it when it turned out to have nothing for this agent.
    let mut skip: Option<(String, Option<tokio::time::Instant>)> = None;
    loop {
        let offered = server_version.borrow_and_update().clone();
        let config = Config::load();
        let running = game.borrow_and_update().running;
        let decision = decide(VERSION, &offered, PUBLIC_KEY.is_some(), !config.disable_auto_update, running);
        if last.as_ref() != Some(&(decision, offered.clone())) {
            log_decision(decision, &offered);
            last = Some((decision, offered.clone()));
        }
        let skipped = skip.as_ref().filter(|(v, _)| *v == offered).map(|(_, until)| *until);
        let due = match skipped {
            None => true,
            Some(Some(at)) => at <= tokio::time::Instant::now(),
            Some(None) => false,
        };
        if decision == Decision::Update && due {
            match update(&config, &exe, platform, &game).await {
                Ok(Outcome::Swapped) => return,
                Ok(Outcome::Nothing) => skip = Some((offered.clone(), None)),
                Ok(Outcome::GameStarted) => skip = None,
                Err(e) => {
                    warn!("update to {offered} failed, keeping {VERSION}: {e}");
                    skip = Some((offered.clone(), Some(tokio::time::Instant::now() + RETRY_AFTER_FAILURE)));
                }
            }
        }
        let retry = skip.as_ref().filter(|(v, _)| *v == offered).and_then(|(_, until)| *until);
        tokio::select! {
            changed = server_version.changed() => if changed.is_err() { return std::future::pending().await },
            changed = game.changed() => if changed.is_err() { return std::future::pending().await },
            () = async { match retry { Some(at) => tokio::time::sleep_until(at).await, None => std::future::pending().await } } => {}
        }
    }
}

fn log_decision(decision: Decision, offered: &str) {
    match decision {
        Decision::DevBuild => info!("built without the update key, so this agent never updates"),
        Decision::Disabled => info!("updates are turned off (disableAutoUpdate)"),
        Decision::UpToDate => {}
        Decision::GameRunning => info!("the server is on {offered}, this agent {VERSION}: updating once VRChat closes"),
        Decision::Update => info!("the server is on {offered}, this agent {VERSION}: updating"),
    }
}

/// How an attempt that did not fail ended.
enum Outcome {
    /// The new binary is in place.
    Swapped,
    /// The server has nothing for this agent: no build for its platform, or its own version.
    Nothing,
    /// VRChat started meanwhile; tried again once it closes.
    GameStarted,
}

async fn update(
    config: &Config,
    exe: &Path,
    platform: &str,
    game: &watch::Receiver<GameStatus>,
) -> Result<Outcome, String> {
    let Some(key) = PUBLIC_KEY else { return Ok(Outcome::Nothing) };
    let manifest: Manifest = serde_json::from_slice(&get(config, "1/agent/update", MAX_MANIFEST).await?)
        .map_err(|e| format!("the manifest: {e}"))?;
    if normalize(&manifest.version) == normalize(VERSION) {
        return Ok(Outcome::Nothing);
    }
    let Some(build) = manifest.platforms.get(platform) else {
        info!("the server carries no {platform} agent for {}", manifest.version);
        return Ok(Outcome::Nothing);
    };
    if already_in_place(exe, build) {
        warn!("the server's agent {} is this one, which says it is {VERSION}; not updating", manifest.version);
        return Ok(Outcome::Nothing);
    }
    info!("downloading {} ({}) for {}", build.file, manifest.version, platform);
    let bytes = get(config, &format!("1/agent/update/{platform}"), MAX_BINARY).await?;
    verify(key, normalize(&manifest.version), platform, build, &bytes)?;
    info!("{} bytes, SHA-256 and signature good", bytes.len());
    if game.borrow().running {
        info!("VRChat started during the download; updating once it closes");
        return Ok(Outcome::GameStarted);
    }
    let exe = exe.to_owned();
    tokio::task::spawn_blocking(move || swap(&exe, &bytes))
        .await
        .map_err(|e| e.to_string())?
        .map_err(|e| format!("could not put the new binary in place: {e}"))?;
    info!("agent {} in place; restarting", manifest.version);
    Ok(Outcome::Swapped)
}

/// Starts the new binary in place of this process, with the same arguments. On Linux the process
/// becomes it (exec), so systemd sees the same service; on Windows it is started detached and this
/// process ends.
pub fn restart(exe: &Path) -> std::io::Error {
    let mut command = std::process::Command::new(exe);
    command.args(std::env::args_os().skip(1));
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        command.exec()
    }
    #[cfg(not(unix))]
    {
        crate::platform::detach(&mut command);
        match command.spawn() {
            Ok(_) => std::process::exit(0),
            Err(e) => e,
        }
    }
}

/// A GET under the server's address with the agent's token: the body of a 200, else an error. The
/// agent has no HTTP client besides its websocket's handshake, so this is a small HTTP/1.1 one on
/// the same TLS (rustls with the system's roots).
async fn get(config: &Config, path: &str, max: usize) -> Result<Vec<u8>, String> {
    request(&config.server_address, path, Auth::Server(&config.bearer_token), None, max).await
}

pub(crate) enum Auth<'a> {
    Server(&'a str),
    Voice(&'a str),
}

pub(crate) fn voice_transport(url: &url::Url) -> bool {
    url.scheme() == "https"
        || (url.scheme() == "http"
            && match url.host() {
                Some(url::Host::Ipv4(ip)) => ip.is_loopback(),
                Some(url::Host::Ipv6(ip)) => ip.is_loopback(),
                _ => false,
            })
}

/// Voice uses the same certificate store and response limits as updates. The inference service
/// has a separate credential and never receives the VRCXD token.
pub(crate) async fn request(
    address: &str,
    path: &str,
    auth: Auth<'_>,
    body: Option<&str>,
    max: usize,
) -> Result<Vec<u8>, String> {
    let url = url::Url::parse(address.trim()).map_err(|e| e.to_string())?;
    let host = url.host_str().ok_or("the server address has no host")?.to_owned();
    let port = url.port_or_known_default().ok_or("the server address has no port")?;
    let full_path = format!("{}/{path}", url.path().trim_end_matches('/'));
    let (header, token) = match auth {
        Auth::Server(t) => ("VrcxToken: ", t.trim()),
        Auth::Voice(t) if voice_transport(&url) => ("Authorization: Bearer ", t.trim()),
        Auth::Voice(_) => return Err("voice requires HTTPS".into()),
    };
    if token.is_empty() || token.chars().any(char::is_control) || path.chars().any(char::is_control) {
        return Err("invalid request".into());
    }
    let host_header = url.port().map_or_else(|| host.clone(), |p| format!("{host}:{p}"));
    let method = if body.is_some() { "POST" } else { "GET" };
    let content =
        body.map(|b| format!("Content-Type: application/json\r\nContent-Length: {}\r\n", b.len())).unwrap_or_default();
    // Older coordinators ignore this header and keep their manual status flow.
    let research = if path == "v1/turn" && matches!(auth, Auth::Voice(_)) { "VRCXD-Research: poll\r\n" } else { "" };
    let request = format!(
        "{method} {full_path} HTTP/1.1\r\nHost: {host_header}\r\n{header}{token}\r\nUser-Agent: vrcxd-agent/{VERSION}\r\nAccept-Encoding: identity\r\nConnection: close\r\n{research}{content}\r\n{}",
        body.unwrap_or_default()
    );
    let fetch = async {
        let tcp = tokio::net::TcpStream::connect((host.trim_start_matches('[').trim_end_matches(']'), port))
            .await
            .map_err(|e| e.to_string())?;
        match url.scheme() {
            "https" | "wss" => {
                let name = rustls::pki_types::ServerName::try_from(
                    host.trim_start_matches('[').trim_end_matches(']').to_owned(),
                )
                .map_err(|e| e.to_string())?;
                let tls = tokio_rustls::TlsConnector::from(tls_config(voice_root(
                    &auth,
                    &url,
                    &crate::platform::data_dir(),
                )?)?)
                .connect(name, tcp)
                .await
                .map_err(|e| e.to_string())?;
                exchange(tls, &request, max).await
            }
            _ => exchange(tcp, &request, max).await,
        }
    };
    let raw = tokio::time::timeout(REQUEST_TIMEOUT, fetch).await.map_err(|_| format!("{full_path} timed out"))??;
    match parse_response(&raw)? {
        (200, body) if body.len() <= max => Ok(body),
        (200, _) => Err("the answer is too large".into()),
        (status, _) => Err(format!("{full_path} answered {status}")),
    }
}

/// Only the status is safe to display for voice requests. A URL can contain private data.
pub(crate) fn response_status(error: &str) -> Option<u16> {
    error.rsplit_once(" answered ")?.1.parse().ok()
}

// A self-hosted worker can use a private CA without granting it any trust
// over agent updates, VRCXD or another speech provider.
fn voice_root(auth: &Auth<'_>, url: &url::Url, dir: &std::path::Path) -> Result<Option<Vec<u8>>, String> {
    if !matches!(auth, Auth::Voice(_)) || url.scheme() != "https" {
        return Ok(None);
    }
    #[derive(serde::Deserialize)]
    struct Trust {
        origin: String,
        ca: String,
    }
    let bytes = match std::fs::read(dir.join("voice-trust.json")) {
        Ok(b) => b,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(_) => return Err("cannot read voice trust file".into()),
    };
    let trust: Trust = serde_json::from_slice(&bytes).map_err(|_| "invalid voice trust file")?;
    if url.origin().ascii_serialization() != trust.origin {
        return Ok(None);
    }
    base64::engine::general_purpose::STANDARD.decode(trust.ca).map(Some).map_err(|_| "invalid voice CA".into())
}

fn tls_config(private_root: Option<Vec<u8>>) -> Result<Arc<rustls::ClientConfig>, String> {
    let mut roots = rustls::RootCertStore::empty();
    if let Some(cert) = private_root {
        roots.add(cert.into()).map_err(|_| "invalid voice CA")?;
    } else {
        let found = rustls_native_certs::load_native_certs();
        roots.add_parsable_certificates(found.certs);
    }
    if roots.is_empty() {
        return Err("no trusted root certificates found on this PC".into());
    }
    Ok(Arc::new(rustls::ClientConfig::builder().with_root_certificates(roots).with_no_client_auth()))
}

async fn exchange<S: AsyncRead + AsyncWrite + Unpin>(
    mut stream: S,
    request: &str,
    max: usize,
) -> Result<Vec<u8>, String> {
    stream.write_all(request.as_bytes()).await.map_err(|e| e.to_string())?;
    // TLS can accept the last part of a recording into its send buffer. Reading
    // the response does not flush it, leaving the server waiting for the body.
    stream.flush().await.map_err(|e| e.to_string())?;
    let mut raw = Vec::new();
    // Headers and chunk lines on top of the body.
    let limit = (max + 64 * 1024) as u64;
    (&mut stream).take(limit + 1).read_to_end(&mut raw).await.map_err(|e| e.to_string())?;
    if raw.len() as u64 > limit {
        return Err("the answer is too large".into());
    }
    Ok(raw)
}

/// A whole HTTP/1.1 response (the connection was closed after it) as its status and body.
pub fn parse_response(raw: &[u8]) -> Result<(u16, Vec<u8>), String> {
    let mut headers = [httparse::EMPTY_HEADER; 64];
    let mut response = httparse::Response::new(&mut headers);
    let start = match response.parse(raw).map_err(|e| format!("not an HTTP answer: {e}"))? {
        httparse::Status::Complete(n) => n,
        httparse::Status::Partial => return Err("the answer ended in its headers".into()),
    };
    let status = response.code.unwrap_or_default();
    let header = |name: &str| {
        response
            .headers
            .iter()
            .find(|h| h.name.eq_ignore_ascii_case(name))
            .map(|h| String::from_utf8_lossy(h.value).trim().to_ascii_lowercase())
    };
    let rest = &raw[start..];
    let body = if header("transfer-encoding").is_some_and(|t| t.ends_with("chunked")) {
        dechunk(rest)?
    } else if let Some(length) = header("content-length") {
        let length: usize = length.parse().map_err(|_| "a bad Content-Length")?;
        if rest.len() < length {
            return Err(format!("the answer ended after {} of {length} bytes", rest.len()));
        }
        rest[..length].to_vec()
    } else {
        rest.to_vec()
    };
    Ok((status, body))
}

fn dechunk(mut rest: &[u8]) -> Result<Vec<u8>, String> {
    let mut body = Vec::new();
    loop {
        let line_end = rest.windows(2).position(|w| w == b"\r\n").ok_or("a chunk without its size line")?;
        let size_text = String::from_utf8_lossy(&rest[..line_end]);
        let size = usize::from_str_radix(size_text.split(';').next().unwrap_or_default().trim(), 16)
            .map_err(|_| format!("a bad chunk size {size_text:?}"))?;
        rest = &rest[line_end + 2..];
        if size == 0 {
            return Ok(body);
        }
        if rest.len() < size + 2 {
            return Err("the answer ended inside a chunk".into());
        }
        body.extend_from_slice(&rest[..size]);
        rest = &rest[size + 2..];
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn private_ca_only_applies_to_voice_on_one_https_origin() {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path();
        let voice = super::Auth::Voice("test");
        let url = url::Url::parse("https://worker.invalid:8443/v1").unwrap();
        assert!(super::voice_root(&voice, &url, root).unwrap().is_none());
        std::fs::write(root.join("voice-trust.json"), r#"{"origin":"https://worker.invalid:8443","ca":"AQID"}"#)
            .unwrap();
        assert_eq!(super::voice_root(&voice, &url, root).unwrap(), Some(vec![1, 2, 3]));
        assert!(super::voice_root(&super::Auth::Server("test"), &url, root).unwrap().is_none());
        let other = url::Url::parse("https://worker.invalid").unwrap();
        assert!(super::voice_root(&voice, &other, root).unwrap().is_none());
        assert!(super::tls_config(Some(vec![1, 2, 3])).is_err());
    }

    use super::*;

    /// A key pair made with `openssl genpkey -algorithm ed25519`, as `scripts/update-key.sh` makes
    /// the real one, and a signature `openssl pkeyutl -sign -rawin` made over
    /// `statement("2.1.0", "windows-x64", sha256_hex(b"new agent"))`, as `scripts/sign-update.sh` does.
    const TEST_PUBLIC_KEY: &str = "ITUJQTGDWzOth/CrJQF6KQkkRdqjJkhyqb5RKdmeEfs=";
    const OTHER_PUBLIC_KEY: &str = "Jw23QaR/Co+CRmm5BV17xmVGXiIaY7v9VghegEFnV7w=";
    const TEST_SIGNATURE: &str =
        "X6BJvPotOinXtkFZrpYfFSYH2Z1Cwz/Gr0MfhKzRGU14lDSQLb0fRcgDGCCckXTeMLemqix1Fu6E3VUtjoZDAA==";

    fn build(bytes: &[u8], signature: &str) -> Build {
        Build { file: "vrcxd-agent-windows-x64.exe".into(), sha256: sha256_hex(bytes), signature: signature.into() }
    }

    // Going back to an older version was not possible.
    #[test]
    fn upstream_1395_an_agent_follows_its_servers_version_down_as_well_as_up() {
        assert_eq!(decide("2.0.0", "2.1.0", true, true, false), Decision::Update);
        assert_eq!(decide("2.1.0", "2.0.0", true, true, false), Decision::Update);
        assert_eq!(decide("2.1.0", "2.1.0+0123abc", true, true, false), Decision::UpToDate);
        // A server that said nothing (an old one, or not connected yet) is not a version.
        assert_eq!(decide("2.1.0", "", true, true, false), Decision::UpToDate);
    }

    #[test]
    fn never_while_vrchat_runs() {
        assert_eq!(decide("2.0.0", "2.1.0", true, true, true), Decision::GameRunning);
    }

    // Package maintainers asked for builds that never update themselves, and turning updates off had
    // no effect in a finished build.
    #[test]
    fn upstream_1465_1490_a_build_without_the_key_or_with_updates_off_never_updates() {
        assert_eq!(decide("0.1.0", "2.1.0", false, true, false), Decision::DevBuild);
        assert_eq!(decide("2.0.0", "2.1.0", true, false, false), Decision::Disabled);
    }

    #[test]
    fn a_build_signed_with_the_key_verifies() {
        let bytes = b"new agent";
        assert_eq!(verify(TEST_PUBLIC_KEY, "2.1.0", "windows-x64", &build(bytes, TEST_SIGNATURE), bytes), Ok(()));
    }

    // The update on offer was not the version it was named after, so the app updated itself at every
    // start and closed.
    #[test]
    fn upstream_787_a_build_offered_under_the_wrong_version_is_not_put_in_place_again() {
        let dir = tempfile::tempdir().unwrap();
        let exe = dir.path().join("vrcxd-agent.exe");
        std::fs::write(&exe, b"old").unwrap();
        let mislabelled = build(b"new", "");
        assert!(!already_in_place(&exe, &mislabelled));
        swap(&exe, b"new").unwrap();
        // The restarted agent still names another version than the server does.
        assert_eq!(decide("2.0.0", "2.1.0", true, true, false), Decision::Update);
        assert!(already_in_place(&exe, &mislabelled));
        assert!(!already_in_place(&dir.path().join("missing"), &mislabelled));
    }

    // An update downloaded another platform's file and replaced the app with it, which then no
    // longer started.
    #[test]
    fn upstream_1347_1333_a_wrong_tampered_or_borrowed_build_is_refused() {
        let bytes = b"new agent";
        // The file changed after signing, with the manifest's hash changed to match it.
        let tampered = b"new agenT";
        assert!(verify(TEST_PUBLIC_KEY, "2.1.0", "windows-x64", &build(tampered, TEST_SIGNATURE), tampered).is_err());
        // The file does not match the hash the manifest gives.
        assert!(verify(TEST_PUBLIC_KEY, "2.1.0", "windows-x64", &build(bytes, TEST_SIGNATURE), tampered).is_err());
        assert!(verify(OTHER_PUBLIC_KEY, "2.1.0", "windows-x64", &build(bytes, TEST_SIGNATURE), bytes).is_err());
        // The signature holds for one version and one platform only.
        assert!(verify(TEST_PUBLIC_KEY, "2.0.0", "windows-x64", &build(bytes, TEST_SIGNATURE), bytes).is_err());
        assert!(verify(TEST_PUBLIC_KEY, "2.1.0", "linux-x64", &build(bytes, TEST_SIGNATURE), bytes).is_err());
        assert!(verify(TEST_PUBLIC_KEY, "2.1.0", "windows-x64", &build(bytes, "bm90IGEgc2lnbmF0dXJl"), bytes).is_err());
        assert!(verify(TEST_PUBLIC_KEY, "2.1.0", "windows-x64", &build(bytes, "%%%"), bytes).is_err());
    }

    #[test]
    fn the_statement_is_what_the_server_and_ci_sign() {
        assert_eq!(statement("2.1.0", "linux-x64", "ab"), "vrcxd-agent-update\n2.1.0\nlinux-x64\nab\n");
        assert_eq!(normalize("2.1.0+0123abc"), "2.1.0");
    }

    // Updating from inside the app, wherever it was unpacked: the updater ran a setup that installed
    // to a folder of its own.
    #[test]
    fn upstream_70_299_a_swap_puts_the_new_binary_in_place_and_keeps_the_old_one_aside() {
        let dir = tempfile::tempdir().unwrap();
        let exe = dir.path().join("vrcxd-agent.exe");
        std::fs::write(&exe, b"old").unwrap();
        std::fs::write(old_path(&exe), b"older still").unwrap();

        swap(&exe, b"new").unwrap();

        assert_eq!(std::fs::read(&exe).unwrap(), b"new");
        assert_eq!(std::fs::read(old_path(&exe)).unwrap(), b"old");
        assert!(!dir.path().join("vrcxd-agent.exe.new").exists());
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            assert_ne!(std::fs::metadata(&exe).unwrap().permissions().mode() & 0o111, 0);
        }
        remove_leftover(&exe);
        assert!(!old_path(&exe).exists());
        assert_eq!(std::fs::read(&exe).unwrap(), b"new");
    }

    #[test]
    fn a_failed_swap_leaves_the_running_binary_where_it_was() {
        let dir = tempfile::tempdir().unwrap();
        // No binary to move aside: the rename fails, and nothing new is left behind.
        let exe = dir.path().join("vrcxd-agent");
        assert!(swap(&exe, b"new").is_err());
        assert!(!exe.exists());
        assert!(!dir.path().join("vrcxd-agent.new").exists());
    }

    // Turning an update down ended the app, on every start. An update that cannot be put in place
    // leaves the running agent's file alone, and `run` goes on with it.
    #[test]
    fn upstream_320_an_update_that_fails_keeps_the_agent_that_runs() {
        let dir = tempfile::tempdir().unwrap();
        let exe = dir.path().join("vrcxd-agent.exe");
        std::fs::write(&exe, b"running").unwrap();
        // A folder in the way of the old binary cannot be removed as a file, on either system.
        std::fs::create_dir(old_path(&exe)).unwrap();

        assert!(swap(&exe, b"new").is_err());

        assert_eq!(std::fs::read(&exe).unwrap(), b"running");
        assert!(!dir.path().join("vrcxd-agent.exe.new").exists());
    }

    #[test]
    fn a_response_is_read_by_its_length_its_chunks_or_to_its_end() {
        let sized = b"HTTP/1.1 200 OK\r\nContent-Length: 5\r\nContent-Type: application/json\r\n\r\nhello";
        assert_eq!(parse_response(sized), Ok((200, b"hello".to_vec())));
        let chunked = b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nhel\r\n2;x=y\r\nlo\r\n0\r\n\r\n";
        assert_eq!(parse_response(chunked), Ok((200, b"hello".to_vec())));
        assert_eq!(parse_response(b"HTTP/1.0 404 Not Found\r\n\r\nno"), Ok((404, b"no".to_vec())));
        assert!(parse_response(b"HTTP/1.1 200 OK\r\nContent-Length: 9\r\n\r\nshort").is_err());
        assert!(parse_response(b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n9\r\nshort").is_err());
        assert!(parse_response(b"HTTP/1.1 200 OK\r\nContent").is_err());
    }

    /// The manifest and the build fetched from a local server with the token, as the update does.
    #[tokio::test]
    async fn flush_the_buffered_upload_before_waiting_for_an_answer() {
        let (client, mut server) = tokio::io::duplex(1024);
        let client = tokio::io::BufStream::new(client);
        let peer = async move {
            let mut bytes = [0; 4];
            server.read_exact(&mut bytes).await.unwrap();
            assert_eq!(&bytes, b"clip");
            server.write_all(b"ok").await.unwrap();
        };
        let result = tokio::time::timeout(std::time::Duration::from_secs(2), async {
            tokio::join!(exchange(client, "clip", 2), peer).0
        })
        .await
        .unwrap()
        .unwrap();
        assert_eq!(result, b"ok");
    }

    #[tokio::test]
    async fn get_sends_the_token_and_reads_the_body() {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = format!("http://{}/base/", listener.local_addr().unwrap());
        let server = tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.unwrap();
            let mut request = Vec::new();
            let mut buf = [0u8; 1024];
            while !request.windows(4).any(|w| w == b"\r\n\r\n") {
                let n = stream.read(&mut buf).await.unwrap();
                request.extend_from_slice(&buf[..n]);
            }
            stream
                .write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 27\r\n\r\n{\"version\":\"2.1.0\"}        ")
                .await
                .unwrap();
            String::from_utf8(request).unwrap()
        });
        let config = Config { server_address: address, bearer_token: "secret-token".into(), ..Default::default() };

        let body = get(&config, "1/agent/update", MAX_MANIFEST).await.unwrap();

        let manifest: Manifest = serde_json::from_slice(&body).unwrap();
        assert_eq!(manifest.version, "2.1.0");
        assert!(manifest.platforms.is_empty());
        let request = server.await.unwrap();
        assert!(request.starts_with("GET /base/1/agent/update HTTP/1.1\r\n"), "{request}");
        assert!(request.contains("\r\nVrcxToken: secret-token\r\n"), "{request}");
    }

    #[tokio::test]
    async fn a_refused_get_is_an_error_and_a_bad_token_is_never_sent() {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = format!("http://{}", listener.local_addr().unwrap());
        tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.unwrap();
            let mut buf = [0u8; 1024];
            let _ = stream.read(&mut buf).await;
            stream.write_all(b"HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\n\r\n").await.unwrap();
        });
        let config = Config { server_address: address.clone(), bearer_token: "t".into(), ..Default::default() };
        assert_eq!(get(&config, "1/agent/update", MAX_MANIFEST).await, Err("/1/agent/update answered 401".into()));
        let injected = Config { server_address: address, bearer_token: "t\r\nX: y".into(), ..Default::default() };
        assert!(get(&injected, "1/agent/update", MAX_MANIFEST).await.is_err());
    }

    // The restart that finished an update dropped what the app had been started with.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_946_the_restart_after_an_update_keeps_the_arguments() {
        use crate::platform::tests::in_child;
        let dir = tempfile::tempdir().unwrap();
        let test = concat!(module_path!(), "::upstream_946_the_restart_after_an_update_keeps_the_arguments");
        if !in_child(test, &[("VRCXD_TEST_DIR", dir.path().as_os_str())]) {
            return;
        }
        // Run twice: by the parent, then by `restart` in that process's place.
        let before = PathBuf::from(std::env::var_os("VRCXD_TEST_DIR").unwrap()).join("arguments");
        let arguments = std::env::args().skip(1).collect::<Vec<_>>().join("\n");
        match std::fs::read_to_string(&before) {
            Ok(before) => assert_eq!(arguments, before),
            Err(_) => {
                std::fs::write(&before, &arguments).unwrap();
                let e = restart(&std::env::current_exe().unwrap());
                panic!("did not restart: {e}");
            }
        }
    }
}
