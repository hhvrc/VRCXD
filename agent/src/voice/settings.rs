//! A short-lived, PC-only editor. The remote web client may ask to open the
//! window, but cannot supply settings, read credentials or turn on a microphone.
use super::{Options, capture, training};
use crate::{config::Config, platform};
use base64::{Engine, engine::general_purpose::URL_SAFE_NO_PAD};
use ring::rand::{SecureRandom, SystemRandom};
use serde_json::{Value, json};
use std::{io, time::Duration};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpStream},
    sync::Notify,
    time::timeout,
};

static OPEN: Notify = Notify::const_new();
type Result<T> = std::result::Result<T, &'static str>;
const HTML: &str = include_str!("settings.html");
const SCRIPT: &str = include_str!("settings.js");
const LIMIT: usize = 1024 * 1024;

pub fn open() {
    OPEN.notify_one();
}

pub async fn run() {
    loop {
        OPEN.notified().await;
        match session().await {
            Ok(true) => return,
            Ok(false) => (),
            Err(_) => super::feedback("Could not open voice settings."),
        }
    }
}

#[cfg(windows)]
pub fn standalone() -> std::process::ExitCode {
    use std::process::ExitCode;
    let Ok(_lock) = crate::instance_lock() else { return ExitCode::FAILURE };
    let Ok(rt) = tokio::runtime::Builder::new_current_thread().enable_all().build() else { return ExitCode::FAILURE };
    match rt.block_on(session()) {
        Ok(true) => {
            drop(_lock);
            let Ok(exe) = std::env::current_exe() else { return ExitCode::FAILURE };
            let mut cmd = std::process::Command::new(exe);
            platform::detach(&mut cmd);
            if cmd.arg("run").spawn().is_err() {
                return ExitCode::FAILURE;
            }
            ExitCode::SUCCESS
        }
        Ok(false) => ExitCode::SUCCESS,
        Err(_) => ExitCode::FAILURE,
    }
}

fn window(url: &str) -> io::Result<()> {
    // App mode gives the editor its own small window. No web runtime is kept
    // alive by the agent once the settings window has been closed.
    #[cfg(windows)]
    for root in ["ProgramFiles(x86)", "ProgramFiles"] {
        let Some(dir) = std::env::var_os(root) else { continue };
        let edge = std::path::PathBuf::from(dir).join("Microsoft/Edge/Application/msedge.exe");
        if edge.is_file()
            && std::process::Command::new(edge).arg(format!("--app={url}")).arg("--window-size=670,790").spawn().is_ok()
        {
            return Ok(());
        }
    }
    platform::open_url(url)
}

async fn session() -> io::Result<bool> {
    let listener = TcpListener::bind((std::net::Ipv4Addr::LOCALHOST, 0)).await?;
    let host = listener.local_addr()?.to_string();
    let mut random = [0; 32];
    SystemRandom::new().fill(&mut random).map_err(|_| io::Error::other("settings session"))?;
    let key = URL_SAFE_NO_PAD.encode(random);
    let url = format!("http://{host}/#{key}");
    let mut editor = Editor::default();
    window(&url)?;
    let end = tokio::time::sleep(Duration::from_secs(20 * 60));
    tokio::pin!(end);
    loop {
        let (mut socket, _) = tokio::select! {
            _ = &mut end => return Ok(false),
            _ = OPEN.notified() => { window(&url)?; continue; }
            pair = listener.accept() => pair?,
        };
        let Ok(Ok(action)) = timeout(Duration::from_secs(3), receive(&mut socket, &host, &key)).await else { continue };
        let (kind, body) = match action {
            Call::Page => ("text/html", HTML.to_owned()),
            Call::Script => ("text/javascript", SCRIPT.to_owned()),
            Call::Action(data) => {
                let result = editor.apply(data).await.unwrap_or_else(|why| json!({"error":why}));
                ("application/json", result.to_string())
            }
        };
        let response = format!(
            "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: {kind}; charset=utf-8\r\nContent-Length: {}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nContent-Security-Policy: default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'\r\n\r\n{body}",
            body.len()
        );
        let _ = timeout(Duration::from_secs(2), socket.write_all(response.as_bytes())).await;
        if editor.saved {
            return Ok(true);
        }
        if editor.closed {
            return Ok(false);
        }
    }
}

enum Call {
    Page,
    Script,
    Action(Value),
}

async fn receive(socket: &mut TcpStream, host: &str, key: &str) -> Result<Call> {
    let mut bytes = Vec::new();
    let mut chunk = [0; 4096];
    loop {
        let n = socket.read(&mut chunk).await.map_err(|_| "read")?;
        if n == 0 || bytes.len() > 16384 {
            return Err("headers");
        }
        bytes.extend_from_slice(&chunk[..n]);
        let mut headers = [httparse::EMPTY_HEADER; 48];
        let mut request = httparse::Request::new(&mut headers);
        let httparse::Status::Complete(start) = request.parse(&bytes).map_err(|_| "headers")? else { continue };
        let header = |name: &str| {
            request
                .headers
                .iter()
                .find(|h| h.name.eq_ignore_ascii_case(name))
                .and_then(|h| std::str::from_utf8(h.value).ok())
        };
        if header("host") != Some(host) || header("transfer-encoding").is_some() {
            return Err("host");
        }
        match (request.method, request.path) {
            (Some("GET"), Some("/")) => return Ok(Call::Page),
            (Some("GET"), Some("/settings.js")) => return Ok(Call::Script),
            (Some("POST"), Some("/action"))
                if header("origin") == Some(format!("http://{host}").as_str())
                    && header("x-voice-session") == Some(key)
                    && header("content-type") == Some("application/json") => {}
            _ => return Err("denied"),
        }
        let size =
            header("content-length").and_then(|v| v.parse::<usize>().ok()).filter(|n| *n <= LIMIT).ok_or("length")?;
        let received = bytes.len();
        if received > start + size {
            return Err("body");
        }
        bytes.resize(start + size, 0);
        socket.read_exact(&mut bytes[received..]).await.map_err(|_| "body")?;
        return serde_json::from_slice(&bytes[start..]).map(Call::Action).map_err(|_| "json");
    }
}

#[derive(Default)]
struct Editor {
    profiles: super::commands::remote::Profiles,
    original: Option<Vec<u8>>,
    loaded: bool,
    saved: bool,
    closed: bool,
    samples: Vec<Vec<i16>>,
    device: Option<(String, String)>,
}

fn read() -> Result<Option<Vec<u8>>> {
    match std::fs::read(super::path()) {
        Ok(data) => Ok(Some(data)),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
        _ => Err("Could not read voice.json."),
    }
}

// JavaScript serializes 1.0 as 1, which would switch an OSC float to an integer.
fn map_controls(value: &mut Value, encode: bool) {
    fn fields<'a>(v: &'a mut Value, name: &str) -> impl Iterator<Item = &'a mut Value> {
        v.get_mut(name).and_then(Value::as_object_mut).into_iter().flat_map(|m| m.values_mut())
    }
    for account in fields(value, "accounts") {
        for preset in fields(account, "presets") {
            for v in fields(preset, "values") {
                if encode && v.is_f64() {
                    *v = json!({"float":v});
                } else if !encode && let Some(n) = v["float"].as_f64() {
                    *v = Value::from(n);
                }
            }
        }
    }
}

fn redacted(bytes: Option<&[u8]>) -> Result<Value> {
    let mut value: Value = match bytes {
        Some(b) => {
            let _: Options =
                serde_json::from_slice(b).map_err(|_| "Invalid voice.json. Repair the file before editing.")?;
            serde_json::from_slice(b).map_err(|_| "Invalid settings.")?
        }
        None => {
            json!({"enabled":false, "worker":"", "language":"auto","allowAi":false,"hotkey":"Ctrl+Shift+F8","capture":capture::CaptureConfig::default(),"accounts":{}})
        }
    };
    map_controls(&mut value, true);
    let token = value.as_object_mut().ok_or("Invalid settings.")?.remove("token");
    Ok(json!({"options":value,"hasToken":token.and_then(|v|v.as_str().map(|s|!s.is_empty())).unwrap_or(false)}))
}

fn candidate(mut value: Value, original: Option<&[u8]>, server_token: &str) -> Result<Options> {
    if !value.is_object() {
        return Err("Missing settings.");
    }
    if value.get("token").is_none()
        && let Some(data) = original
    {
        let old: Options = serde_json::from_slice(data).map_err(|_| "Invalid saved settings.")?;
        if !old.token.is_empty() && value["worker"] != old.worker {
            return Err("Enter a new token when changing the worker address.");
        }
        value["token"] = Value::String(old.token);
    }
    map_controls(&mut value, false);
    let o: Options = serde_json::from_value(value).map_err(|_| "Invalid preset or voice setting.")?;
    if !o.token.is_empty() && o.token.trim() == server_token.trim() {
        return Err("Use a dedicated voice token, never the VRCXD API token.");
    }
    Ok(o)
}

impl Editor {
    async fn apply(&mut self, data: Value) -> Result<Value> {
        let action = data["action"].as_str().ok_or("Missing action.")?;
        if action == "close" {
            self.closed = true;
            return Ok(json!({}));
        }
        if action == "load" {
            if self.loaded && self.original != read()? {
                return Err("Settings changed. Close and reopen the editor.");
            }
            self.original = read()?;
            let mut result = redacted(self.original.as_deref())?;
            self.profiles.clear();
            if result["options"]["serverProfiles"] == true {
                if let Some(accounts) = result["options"]["accounts"].as_object_mut() {
                    for (id, value) in accounts {
                        let snapshot = super::commands::remote::Remote::get(&Config::load(), id).await?;
                        *value = json!(snapshot.profile);
                        self.profiles.insert(id.clone(), snapshot);
                    }
                }
                map_controls(&mut result["options"], true);
            }
            result["microphones"] = json!(tokio::task::spawn_blocking(capture::microphones).await.unwrap_or_default());
            result["muted"] = json!(super::disabled().exists());
            result["trained"] = json!(training::Training::read(&training::file())?.has_calibration());
            self.loaded = true;
            return Ok(result);
        }
        if !self.loaded || self.original != read()? {
            return Err("Settings changed. Reopen the editor.");
        }
        if action == "browse" {
            let path =
                tokio::task::spawn_blocking(|| rfd::FileDialog::new().add_filter("Wake model", &["onnx"]).pick_file())
                    .await
                    .map_err(|_| "Cannot open file picker.")?;
            return Ok(json!({"path":path}));
        }
        let mut o = candidate(data["options"].clone(), self.original.as_deref(), &Config::load().bearer_token)?;
        match action {
            "test" => {
                o.enabled = true;
                super::validate_worker(&o)?;
                training::transcribe(&o, &vec![0; 16000]).await?;
                Ok(json!({"ready":true}))
            }
            "record" => {
                if !o.enabled || super::disabled().exists() {
                    return Err("Enable voice and unmute the tray microphone before calibrating.");
                }
                self.record(o.capture, data["step"].as_u64().ok_or("Select a calibration step.")? as usize).await
            }
            "save" => {
                super::validate(&o)?;
                #[cfg(windows)]
                if let Some(key) = o.hotkey.as_deref().filter(|s| !s.is_empty()) {
                    crate::tray::hotkey::Hotkey::parse(key).map_err(|_| "Invalid push-to-talk shortcut.")?;
                }
                if o.enabled && !o.capture.wake_model.is_empty() {
                    let mic = o.capture.clone();
                    tokio::task::spawn_blocking(move || capture::validate_model(&mic))
                        .await
                        .map_err(|_| "Cannot check wake model.")??;
                }
                if !(300..=3000).contains(&o.capture.silence_ms) || !(0.01..=1.0).contains(&o.capture.threshold) {
                    return Err("Check silence duration and wake threshold.");
                }
                let path = super::path();
                std::fs::create_dir_all(platform::data_dir()).map_err(|_| "Cannot create the settings directory.")?;
                if o.server_profiles {
                    super::commands::remote::store(&Config::load(), &mut o, &mut self.profiles).await?;
                } else if !self.profiles.is_empty() && !o.accounts.is_empty() {
                    return Err("Remove linked accounts before switching to PC-only profiles.");
                }
                let bytes = serde_json::to_vec_pretty(&o).map_err(|_| "Cannot encode settings.")?;
                if bytes.len() > LIMIT {
                    return Err("Voice settings are too large.");
                }
                private_write(&path, &bytes)?;
                if data["replaceCalibration"] == true {
                    training::clear_calibration()?;
                }
                self.saved = true;
                Ok(json!({"saved":true}))
            }
            _ => Err("Unknown action."),
        }
    }

    async fn record(&mut self, mic: capture::CaptureConfig, step: usize) -> Result<Value> {
        let device = (mic.microphone.clone(), mic.wake_model.clone());
        if step == 0 {
            self.samples.clear();
            self.device = Some(device.clone());
        }
        let total = if mic.wake_model.is_empty() || mic.wake_model.starts_with("speech:") { 4 } else { 7 };
        if self.device.as_ref() != Some(&device) || step != self.samples.len() || step >= total {
            return Err("Start calibration again for this microphone and wake model.");
        }
        struct Pause;
        impl Drop for Pause {
            fn drop(&mut self) {
                if let Some(local) = super::LOCAL.get() {
                    local.state.send_modify(|s| s.calibrating = false);
                }
            }
        }
        if let Some(local) = super::LOCAL.get() {
            local.state.send_modify(|s| {
                s.calibrating = true;
                s.push = false;
            });
        }
        let _pause = Pause;
        let config = mic.clone();
        let audio = tokio::task::spawn_blocking(move || capture::sample(&config, if step == 0 { 3 } else { 4 }))
            .await
            .map_err(|_| "Recording failed.")??;
        self.samples.push(audio);
        if step + 1 < total {
            return Ok(json!({"step":step+1}));
        }
        let clips = std::mem::take(&mut self.samples);
        let result = tokio::task::spawn_blocking(move || {
            let mut manual = mic.clone();
            manual.wake_model.clear();
            let mut result = capture::calibrate(&manual, &clips[0], &clips[1..4], &[])?;
            if total == 7 {
                result.threshold = capture::calibrate(&mic, &clips[0], &clips[4..], &clips[1..4])?.threshold;
            } else if mic.wake_model.starts_with("speech:") {
                result.threshold = mic.threshold;
            }
            result.wake_model = mic.wake_model;
            Ok::<_, &'static str>(result)
        })
        .await
        .map_err(|_| "Calibration failed.")??;
        Ok(json!({"capture":result}))
    }
}

fn private_write(path: &std::path::Path, bytes: &[u8]) -> Result<()> {
    use std::io::Write;
    let mut options = std::fs::OpenOptions::new();
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let mut suffix = [0; 12];
    SystemRandom::new().fill(&mut suffix).map_err(|_| "Cannot create temporary settings.")?;
    let temp = path.with_extension(URL_SAFE_NO_PAD.encode(suffix));
    let mut file = options.create_new(true).write(true).open(&temp).map_err(|_| "Cannot create temporary settings.")?;
    let write = file.write_all(bytes).and_then(|_| file.sync_all());
    drop(file);
    write.and_then(|_| std::fs::rename(&temp, path)).map_err(|_| {
        let _ = std::fs::remove_file(temp);
        "Could not save voice settings."
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn token_is_private_and_bound_to_worker_and_float_types_survive() {
        let mut source: Value = serde_json::from_str(include_str!("example.json")).unwrap();
        let token = "w".repeat(40);
        source["token"] = json!(token);
        source["contextual"] = json!(true);
        let key = "/accounts/usr_00000000-0000-0000-0000-000000000000/presets/night mode/values";
        *source.pointer_mut(key).unwrap() = json!({"zero":0.0,"min":-1.0,"max":1.0,"one":1,"toggle":true});
        let bytes = source.to_string();
        let old = Some(bytes.as_bytes());
        let result = redacted(old).unwrap();
        assert!(!result.to_string().contains(&token));
        let mut draft = result["options"].clone();
        draft.pointer_mut(key).unwrap()["max"] = json!({"float":1});
        let saved = candidate(draft.clone(), old, "server").unwrap();
        assert_eq!(saved.token, token);
        assert!(saved.contextual);
        assert_eq!(serde_json::to_value(saved).unwrap().pointer(key), source.pointer(key));
        draft["worker"] = json!("https://different.invalid");
        assert!(candidate(draft.clone(), old, "server").is_err());
        draft["token"] = json!("server");
        assert!(candidate(draft, old, "server").is_err());
    }

    #[test]
    fn private_settings_replace_the_old_file() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("voice.json");
        private_write(&path, b"old").unwrap();
        private_write(&path, b"new").unwrap();
        assert_eq!(std::fs::read(&path).unwrap(), b"new");
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            assert_eq!(path.metadata().unwrap().permissions().mode() & 0o077, 0);
        }
    }

    #[tokio::test(flavor = "current_thread")]
    async fn actions_require_loopback_host_origin_and_session() {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        for (host, origin, key, allowed) in [
            ("local", "local", "secret", true),
            ("bad", "local", "secret", false),
            ("local", "bad", "secret", false),
            ("local", "local", "", false),
        ] {
            let mut socket = TcpStream::connect(addr).await.unwrap();
            let (mut peer, _) = listener.accept().await.unwrap();
            let req = format!(
                "POST /action HTTP/1.1\r\nHost: {host}\r\nOrigin: http://{origin}\r\nX-Voice-Session: {key}\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{{}}"
            );
            socket.write_all(req.as_bytes()).await.unwrap();
            assert_eq!(matches!(receive(&mut peer, "local", "secret").await, Ok(Call::Action(_))), allowed);
        }
    }
}
