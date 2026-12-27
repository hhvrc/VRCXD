//! Notifications on the PC (the original's `DesktopNotification`, `XSNotification` and
//! `OVRTNotification`): the desktop toast, an XSOverlay message over UDP, and OVR Toolkit's HUD
//! and wrist notifications over its local websocket. The server sends the image's bytes.

use std::path::PathBuf;
use std::time::{Duration, SystemTime};

use futures_util::SinkExt;
use serde_json::json;
use tokio_tungstenite::tungstenite::Message;
use tracing::warn;

use super::Answer;
use crate::platform;
use crate::proto::{Capability, ShowNotification};

pub fn capabilities() -> Vec<Capability> {
    let mut caps = vec![Capability::Notifications];
    #[cfg(windows)]
    caps.extend([Capability::Chime, Capability::Speech]);
    #[cfg(not(windows))]
    if let Some(path) = std::env::var_os("PATH") {
        for (exe, cap) in [("spd-say", Capability::Speech), ("paplay", Capability::Chime)] {
            if std::env::split_paths(&path).any(|dir| dir.join(exe).is_file()) {
                caps.push(cap);
            }
        }
    }
    caps
}

/// The original's VRCX icon, shown when a notification has no image.
const VRCX_ICON: &[u8] = include_bytes!("../../assets/vrcx-icon.png");

const XSOVERLAY: &str = "127.0.0.1:42069";
const OVR_TOOLKIT: &str = "ws://127.0.0.1:11450/api";

/// Standard base64 with padding, as the overlays and the original's `Convert.ToBase64String` take it.
pub fn base64(data: &[u8]) -> String {
    use base64::Engine as _;
    base64::engine::general_purpose::STANDARD.encode(data)
}

/// XSNotification's message: taller for longer text, the VRCX icon when there is no image.
pub fn xsoverlay_message(title: &str, content: &str, timeout: u32, opacity: f64, image: &[u8]) -> serde_json::Value {
    let length = content.chars().count();
    let height = if length > 300 {
        250.0
    } else if length > 200 {
        200.0
    } else if length > 100 {
        150.0
    } else {
        110.0
    };
    let icon = if image.is_empty() { VRCX_ICON } else { image };
    json!({
        "messageType": 1,
        "index": 0,
        "volume": 0.0,
        "audioPath": "",
        "timeout": timeout as f32,
        "title": title,
        "content": content,
        "icon": base64(icon),
        "height": height,
        "opacity": opacity as f32,
        "useBase64Icon": true,
        "sourceApp": "VRCX",
    })
}

/// OVRTNotification's messages: the wrist one as "title - body", the HUD one with the icon.
pub fn ovrt_messages(hud: bool, wrist: bool, title: &str, body: &str, image: &[u8]) -> Vec<String> {
    let icon = if image.is_empty() { VRCX_ICON } else { image };
    let mut messages = Vec::new();
    if wrist {
        let inner = json!({ "body": format!("{title} - {body}") }).to_string();
        messages.push(json!({ "messageType": "SendWristNotification", "json": inner }).to_string());
    }
    if hud {
        let inner = json!({ "title": title, "body": body, "icon": base64(icon) }).to_string();
        messages.push(json!({ "messageType": "SendNotification", "json": inner }).to_string());
    }
    messages
}

#[cfg(any(windows, test))]
/// The toast's XML: the image as the app logo, then the bold line and the text, as ToastContentBuilder makes it.
pub fn toast_xml(title: &str, body: &str, image: Option<&std::path::Path>) -> String {
    use crate::vr::svg::escape as xml_escape;
    let mut binding = String::new();
    if let Some(image) = image {
        binding.push_str(&format!(
            "<image placement=\"appLogoOverride\" src=\"{}\"/>",
            xml_escape(&format!("file:///{}", image.display()))
        ));
    }
    for text in [title, body] {
        if !text.is_empty() {
            binding.push_str(&format!("<text>{}</text>", xml_escape(text)));
        }
    }
    format!("<toast><visual><binding template=\"ToastGeneric\">{binding}</binding></visual></toast>")
}

/// The image as a file for the toast, named by its hash; images older than a day are cleared.
fn image_file(image: &[u8]) -> Option<PathBuf> {
    if image.is_empty() {
        return None;
    }
    let dir = platform::data_dir().join("notification-images");
    std::fs::create_dir_all(&dir).ok()?;
    if let Ok(entries) = std::fs::read_dir(&dir) {
        let day = Duration::from_secs(24 * 60 * 60);
        for entry in entries.filter_map(Result::ok) {
            let old =
                entry.metadata().and_then(|m| m.modified()).ok().and_then(|t| SystemTime::now().duration_since(t).ok());
            if old.is_some_and(|age| age > day) {
                let _ = std::fs::remove_file(entry.path());
            }
        }
    }
    let hash = ring::digest::digest(&ring::digest::SHA256, image);
    let name: String = hash.as_ref().iter().take(8).map(|b| format!("{b:02x}")).collect();
    let path = dir.join(format!("{name}.png"));
    if !path.exists() {
        std::fs::write(&path, image).ok()?;
    }
    Some(path)
}

// A started helper can still reject the request. Never include its arguments,
// environment, or output in diagnostics because these can carry private text.
async fn helper(command: &mut tokio::process::Command, limit: Duration) -> std::io::Result<()> {
    succeeded(helper_status(command, limit).await?)
}

fn succeeded(status: std::process::ExitStatus) -> std::io::Result<()> {
    if status.success() { Ok(()) } else { Err(std::io::Error::other(format!("notification helper {status}"))) }
}

async fn helper_status(
    command: &mut tokio::process::Command,
    limit: Duration,
) -> std::io::Result<std::process::ExitStatus> {
    use std::io::{Error, ErrorKind};
    use std::process::Stdio;
    command.kill_on_drop(true).stdout(Stdio::null()).stderr(Stdio::null());
    #[cfg(windows)]
    command.creation_flags(0x0800_0000);
    tokio::time::timeout(limit, command.status())
        .await
        .map_err(|_| Error::new(ErrorKind::TimedOut, "notification helper timed out"))?
}

#[cfg(windows)]
fn powershell(script: &str) -> tokio::process::Command {
    powershell_at(std::path::Path::new("powershell.exe"), script)
}

#[cfg(windows)]
fn powershell_at(program: &std::path::Path, script: &str) -> tokio::process::Command {
    let mut command = tokio::process::Command::new(program);
    command.args(["-NoProfile", "-NonInteractive", "-Command", &format!("$ErrorActionPreference='Stop'; {script}")]);
    command
}

async fn show_toast(title: &str, body: &str, image: Option<&std::path::Path>) -> std::io::Result<()> {
    #[cfg(windows)]
    let mut command = {
        let mut cmd = powershell(
            r"[Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null
            [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime] | Out-Null
            $x = New-Object Windows.Data.Xml.Dom.XmlDocument; $x.LoadXml($env:VRCXD_TOAST)
            [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe').Show([Windows.UI.Notifications.ToastNotification]::new($x))",
        );
        cmd.env("VRCXD_TOAST", toast_xml(title, body, image));
        cmd
    };
    #[cfg(not(windows))]
    let mut command = {
        let mut cmd = tokio::process::Command::new("notify-send");
        if let Some(image) = image {
            cmd.arg("-i").arg(image);
        }
        cmd.arg("--").arg(title).arg(body);
        cmd
    };
    helper(&mut command, Duration::from_secs(6)).await
}

/// The PowerShells to speak with, this PC's own first. A 64-bit program does not see the voices
/// installed for 32-bit ones, which older SAPI voices such as Ivona's are, so there is a second to
/// ask for a voice the first does not have.
#[cfg(windows)]
fn speech_shells() -> Vec<PathBuf> {
    let mut shells = vec![PathBuf::from("powershell.exe")];
    let windows = std::env::var_os("SystemRoot").map(PathBuf::from).unwrap_or_else(|| r"C:\Windows".into());
    shells.extend(Some(windows.join(r"SysWOW64\WindowsPowerShell\v1.0\powershell.exe")).filter(|p| p.is_file()));
    shells
}

/// `speech`'s exit code when this PowerShell has no voice of that name; nothing was said then.
#[cfg(windows)]
const NO_SUCH_VOICE: i32 = 3;

/// Says the text with the voice of this name, or with the default one when it is empty.
#[cfg(windows)]
fn speech(shell: &std::path::Path, text: &str, voice: &str) -> tokio::process::Command {
    // SVSFIsNotXML keeps names and messages literal.
    let script = r"$v = New-Object -ComObject SAPI.SpVoice
        if ($env:VRCXD_VOICE) {
            $found = $false
            foreach ($token in $v.GetVoices()) {
                try {
                    $name = $token.GetDescription()
                    if ($name -eq $env:VRCXD_VOICE -or ($name -replace ' Desktop - ', ' - ') -eq $env:VRCXD_VOICE -or $token.GetAttribute('Name') -eq $env:VRCXD_VOICE) {
                        $v.Voice = $token
                        $found = $true
                        break
                    }
                } catch { continue }
            }
            if (-not $found) { exit NO_SUCH_VOICE }
        }
        $v.Speak($env:VRCXD_SPEECH, 16)"
        .replace("NO_SUCH_VOICE", &NO_SUCH_VOICE.to_string());
    let mut command = powershell_at(shell, &script);
    command.env("VRCXD_SPEECH", text).env("VRCXD_VOICE", voice);
    command
}

const SPEECH_LIMIT: Duration = Duration::from_secs(30);

pub(crate) async fn speak(text: &str, voice: &str) -> std::io::Result<()> {
    // Serialize speech so a burst of notifications cannot talk over itself.
    static VOICE: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());
    let _voice = VOICE.lock().await;
    #[cfg(windows)]
    {
        let shells = speech_shells();
        for shell in shells.iter().filter(|_| !voice.is_empty()) {
            let status = helper_status(&mut speech(shell, text, voice), SPEECH_LIMIT).await?;
            if status.code() != Some(NO_SUCH_VOICE) {
                return succeeded(status);
            }
        }
        // No voice of that name on this PC: the default one, as the browser does.
        helper(&mut speech(&shells[0], text, ""), SPEECH_LIMIT).await
    }
    #[cfg(not(windows))]
    {
        let mut command = tokio::process::Command::new("spd-say");
        if !voice.is_empty() {
            command.arg(format!("--synthesis-voice={voice}"));
        }
        command.args(["--wait", "--", text]);
        let result = helper(&mut command, SPEECH_LIMIT).await;
        if !voice.is_empty() && result.as_ref().is_err_and(|err| err.kind() == std::io::ErrorKind::Other) {
            // Speech Dispatcher can reject a browser-only voice. Never replay after a timeout.
            let mut default = tokio::process::Command::new("spd-say");
            default.args(["--wait", "--", text]);
            return helper(&mut default, SPEECH_LIMIT).await;
        }
        result
    }
}

// A short PCM alert for a PC without the browser's private alarm file.
fn chime_wav(volume: u32) -> Vec<u8> {
    const SAMPLES: u32 = 3200;
    let mut wav = b"RIFF".to_vec();
    wav.extend((36 + SAMPLES * 2).to_le_bytes());
    wav.extend(b"WAVEfmt \x10\0\0\0\x01\0\x01\0");
    wav.extend(16000u32.to_le_bytes());
    wav.extend(32000u32.to_le_bytes());
    wav.extend(b"\x02\0\x10\0data");
    wav.extend((SAMPLES * 2).to_le_bytes());
    for i in 0..SAMPLES {
        let phase = i as f32 * std::f32::consts::TAU * 880.0 / 16000.0;
        let fade = (1.0 - i as f32 / SAMPLES as f32).powi(2);
        wav.extend(((phase.sin() * fade * volume.min(100) as f32 * 160.0) as i16).to_le_bytes());
    }
    wav
}

const MINUTE_BYTES: usize = 60 * 32000;

fn alarm_wav(volume: u32, pcm: &[u8], repeat: bool) -> Vec<u8> {
    let mut wav = chime_wav(volume);
    if !pcm.is_empty() && pcm.len() <= MINUTE_BYTES && pcm.len().is_multiple_of(2) {
        wav.truncate(44);
        for &sample in pcm.as_chunks::<2>().0 {
            let value = i16::from_le_bytes(sample);
            wav.extend(((i32::from(value) * volume.min(100) as i32 / 100) as i16).to_le_bytes());
        }
    } else if repeat {
        wav.resize(44 + 32000, 0);
    }
    if repeat {
        while wav.len() < 44 + MINUTE_BYTES {
            let count = (wav.len() - 44).min(44 + MINUTE_BYTES - wav.len());
            wav.extend_from_within(44..44 + count);
        }
    }
    let length = wav.len() as u32 - 44;
    wav[4..8].copy_from_slice(&(length + 36).to_le_bytes());
    wav[40..44].copy_from_slice(&length.to_le_bytes());
    wav
}

pub(crate) async fn play(wav: Vec<u8>) -> std::io::Result<()> {
    use tokio::io::AsyncWriteExt;
    #[cfg(windows)]
    let mut command = powershell(
        "$s = [IO.MemoryStream]::new(); [Console]::OpenStandardInput().CopyTo($s); $s.Position = 0; [Media.SoundPlayer]::new($s).PlaySync()",
    );
    #[cfg(windows)]
    command.creation_flags(0x0800_0000);
    #[cfg(not(windows))]
    let mut command = tokio::process::Command::new("paplay");
    let mut child = command.kill_on_drop(true).stdin(std::process::Stdio::piped()).spawn()?;
    tokio::time::timeout(Duration::from_secs(66), async {
        child.stdin.take().unwrap().write_all(&wav).await?;
        if child.wait().await?.success() { Ok(()) } else { Err(std::io::Error::other("alarm playback failed")) }
    })
    .await?
}

// Replace the task in socket order, before slower overlay or toast work can reorder actions.
// Dropping the playback future terminates its helper, including a repeating sound.
static ALARM: std::sync::Mutex<Option<tokio::task::JoinHandle<()>>> = std::sync::Mutex::new(None);

pub fn stop_alarm() {
    if let Some(task) = ALARM.lock().unwrap().take() {
        task.abort();
    }
}

pub fn start_alarm(n: &mut ShowNotification) {
    stop_alarm();
    if n.alarm_volume == 0 {
        return;
    }
    let (volume, repeat, pcm) = (n.alarm_volume, n.repeat_alarm, std::mem::take(&mut n.alarm_pcm));
    *ALARM.lock().unwrap() = Some(tokio::spawn(async move {
        if let Err(error) = play(alarm_wav(volume, &pcm, repeat)).await {
            warn!("alarm playback failed: {error}");
        }
    }));
}

// XSOverlay reads one JSON object per IPv4 datagram. Base64 and JSON escaping both add bytes.
const MAX_UDP_PAYLOAD: usize = 65_507;

fn xsoverlay_packet(mut content: &str, timeout: u32, opacity: f64, mut image: &[u8]) -> Vec<u8> {
    if image.len() > MAX_UDP_PAYLOAD / 4 * 3 {
        image = &[];
    }
    loop {
        let packet = xsoverlay_message("VRCX", content, timeout, opacity, image).to_string().into_bytes();
        if packet.len() <= MAX_UDP_PAYLOAD {
            return packet;
        }
        if !image.is_empty() {
            image = &[];
        } else {
            content = &content[..content.floor_char_boundary(content.len() / 2)];
        }
    }
}

async fn send_xsoverlay(packet: Vec<u8>) -> std::io::Result<()> {
    let socket = tokio::net::UdpSocket::bind("127.0.0.1:0").await?;
    socket.send_to(&packet, XSOVERLAY).await.map(drop)
}

async fn send_ovrt(messages: Vec<String>) -> Result<(), String> {
    if messages.is_empty() {
        return Ok(());
    }
    let (mut socket, _) = tokio::time::timeout(Duration::from_secs(3), tokio_tungstenite::connect_async(OVR_TOOLKIT))
        .await
        .map_err(|_| "OVR Toolkit did not answer".to_string())?
        .map_err(|e| e.to_string())?;
    for message in messages {
        socket.send(Message::text(message)).await.map_err(|e| e.to_string())?;
    }
    let _ = socket.close(None).await;
    Ok(())
}

pub async fn show(n: ShowNotification) -> Answer {
    let mut errors = Vec::new();
    let toast = async {
        if !n.desktop {
            return Ok(());
        }
        let image = n.image.clone();
        let path = tokio::task::spawn_blocking(move || image_file(&image)).await.map_err(std::io::Error::other)?;
        show_toast(&n.title, &n.body, path.as_deref()).await
    };
    if n.xsoverlay {
        // On Linux the same message goes to the same port (the original's Linux build does, and
        // labels the switch "WayVR Notifications"); nothing listening is not an error for UDP.
        if let Err(e) = send_xsoverlay(xsoverlay_packet(&n.overlay_text, n.timeout, n.opacity, &n.image)).await {
            errors.push(format!("XSOverlay: {e}"));
        }
    }
    // The original logs and carries on when OVR Toolkit is not running.
    if (n.ovrtoolkit_hud || n.ovrtoolkit_wrist)
        && let Err(e) =
            send_ovrt(ovrt_messages(n.ovrtoolkit_hud, n.ovrtoolkit_wrist, "VRCX", &n.overlay_text, &n.image)).await
    {
        warn!("OVR Toolkit notification not sent: {e}");
    }
    if n.steamvr_overlay {
        let style = crate::vr::hmd::Style { position: n.position.clone(), dark: n.dark, opacity: n.opacity };
        crate::vr::hmd::push(
            n.title.clone(),
            n.body.clone(),
            n.image.clone(),
            Duration::from_secs(u64::from(n.timeout.max(1))),
            style,
        );
    }
    let (desktop, speech) =
        tokio::join!(toast, async { if n.speech.is_empty() { Ok(()) } else { speak(&n.speech, &n.voice).await } });
    for (channel, result) in [("desktop", desktop), ("speech", speech)] {
        if let Err(error) = result {
            errors.push(format!("{channel}: {error}"));
        }
    }
    if errors.is_empty() { Answer::ok() } else { Answer::failed(errors.join("; ")) }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn xsoverlay_keeps_the_text_when_the_encoded_icon_would_overflow_udp() {
        let packet = xsoverlay_packet("hello", 3, 0.5, &vec![42; 49_100]);
        let value: serde_json::Value = serde_json::from_slice(&packet).unwrap();
        assert_eq!(value, xsoverlay_message("VRCX", "hello", 3, 0.5, &[]));

        let text = "🚀\n\"".repeat(12_000);
        let packet = xsoverlay_packet(&text, 3, 0.5, &[]);
        assert!(packet.len() <= MAX_UDP_PAYLOAD);
        let value: serde_json::Value = serde_json::from_slice(&packet).unwrap();
        let sent = value["content"].as_str().unwrap();
        assert!(!sent.is_empty() && text.starts_with(sent));
    }

    // A desktop notification Windows refused closed the app.
    #[tokio::test]
    async fn upstream_839_helper_reports_failure_and_bounds_a_stalled_child() {
        let mut command = tokio::process::Command::new(std::env::current_exe().unwrap());
        command.arg("--invalid-test-argument");
        assert!(helper(&mut command, Duration::from_secs(5)).await.is_err());
        let mut command = tokio::process::Command::new(std::env::current_exe().unwrap());
        command.args(["--exact", "actions::notify::tests::sleep_in_helper"]).env("VRCXD_HELPER_TEST", "1");
        assert_eq!(
            helper(&mut command, Duration::from_millis(300)).await.unwrap_err().kind(),
            std::io::ErrorKind::TimedOut
        );
    }

    // Ivona's voices, which are 32-bit, were listed but another voice or nothing was heard.
    #[cfg(windows)]
    #[tokio::test]
    async fn upstream_239_260_325_a_voice_is_looked_for_among_the_32_bit_ones_too() {
        let limit = Duration::from_secs(30);
        let mut sizes = Vec::new();
        for shell in speech_shells() {
            // Not found is told apart from failing, and nothing is said, so the next one is asked.
            let status = helper_status(&mut speech(&shell, "", "no such voice"), limit).await.unwrap();
            assert_eq!(status.code(), Some(NO_SUCH_VOICE), "{}", shell.display());
            sizes.push(helper_status(&mut powershell_at(&shell, "exit [IntPtr]::Size"), limit).await.unwrap().code());
        }
        assert_eq!(sizes, [Some(8), Some(4)]);
    }

    #[test]
    fn sleep_in_helper() {
        if std::env::var_os("VRCXD_HELPER_TEST").is_some() {
            std::thread::sleep(Duration::from_secs(5));
        }
    }

    #[test]
    fn chime_respects_mute_and_caps_volume() {
        let muted = chime_wav(0);
        assert_eq!(muted.len(), 6444);
        assert!(muted[44..].iter().all(|b| *b == 0));
        assert_ne!(chime_wav(50), muted);
        assert_eq!(chime_wav(100), chime_wav(101));
    }

    #[tokio::test]
    async fn stopping_the_alarm_cancels_a_pending_player_without_waiting_for_the_minute() {
        let task = tokio::spawn(std::future::pending::<()>());
        let handle = task.abort_handle();
        *ALARM.lock().unwrap() = Some(task);
        stop_alarm();
        tokio::task::yield_now().await;
        assert!(handle.is_finished());
        assert!(ALARM.lock().unwrap().is_none());
    }

    #[test]
    fn custom_alarm_scales_signed_pcm_and_caps_repeats_at_a_minute() {
        let sound = alarm_wav(50, &[0, 128, 0, 64], true);
        assert_eq!(sound.len(), 44 + MINUTE_BYTES);
        assert_eq!(&sound[44..52], &[0, 192, 0, 32, 0, 192, 0, 32]);
        assert_eq!(&sound[40..44], &(MINUTE_BYTES as u32).to_le_bytes());
        assert_eq!(alarm_wav(100, &[1], false), chime_wav(100));
        assert_eq!(&alarm_wav(100, &[1, 2], false)[44..], &[1, 2]);
        let default = alarm_wav(80, &[], true);
        assert_eq!(&default[44..32044], &default[32044..64044]);
    }

    #[test]
    fn base64_matches_the_standard() {
        assert_eq!(base64(b""), "");
        assert_eq!(base64(b"f"), "Zg==");
        assert_eq!(base64(b"fo"), "Zm8=");
        assert_eq!(base64(b"foobar"), "Zm9vYmFy");
    }

    #[test]
    fn xsoverlay_gets_the_originals_message() {
        let short = xsoverlay_message("VRCX", "hi", 3, 0.5, &[]);
        assert_eq!(short["height"], json!(110.0));
        assert_eq!(short["useBase64Icon"], json!(true));
        assert_eq!(short["icon"], json!(base64(VRCX_ICON)));
        assert_eq!(xsoverlay_message("VRCX", &"x".repeat(201), 3, 1.0, &[1])["height"], json!(200.0));
    }

    // XSOverlay notifications never showed: the message was never sent, or on Linux never tried.
    #[tokio::test]
    async fn upstream_270_500_an_xsoverlay_notification_reaches_its_port() {
        // The agent sends to XSOverlay's own port and no other, so the test listens there, on this PC
        // only. When something holds it the send cannot be seen, and the test must not pass unseen.
        let overlay = tokio::net::UdpSocket::bind(XSOVERLAY)
            .await
            .expect("UDP port 42069 is taken: close XSOverlay, or whatever else holds it, and run this again");
        let notification = ShowNotification {
            xsoverlay: true,
            overlay_text: "Bee has joined".into(),
            timeout: 3,
            opacity: 1.0,
            // Small, so the datagram is one any loopback carries.
            image: vec![1, 2, 3],
            ..ShowNotification::default()
        };

        assert_eq!(show(notification).await, Answer::ok());

        let mut buffer = vec![0u8; 65_536];
        let n = tokio::time::timeout(Duration::from_secs(5), overlay.recv(&mut buffer)).await.unwrap().unwrap();
        let message: serde_json::Value = serde_json::from_slice(&buffer[..n]).unwrap();
        assert_eq!(message["messageType"], 1);
        assert_eq!(message["content"], "Bee has joined");
        assert_eq!(message["sourceApp"], "VRCX");
        assert_eq!(message["icon"], base64(&[1, 2, 3]));
    }

    #[test]
    fn upstream_749_751_753_ovr_toolkit_gets_wrist_and_hud_messages() {
        let messages = ovrt_messages(true, true, "VRCX", "Bee is online", &[1, 2, 3]);
        assert_eq!(messages.len(), 2);
        let wrist: serde_json::Value = serde_json::from_str(&messages[0]).unwrap();
        assert_eq!(wrist["messageType"], "SendWristNotification");
        assert_eq!(
            serde_json::from_str::<serde_json::Value>(wrist["json"].as_str().unwrap()).unwrap()["body"],
            "VRCX - Bee is online"
        );
        let hud: serde_json::Value = serde_json::from_str(&messages[1]).unwrap();
        assert_eq!(hud["messageType"], "SendNotification");
        let body: serde_json::Value = serde_json::from_str(hud["json"].as_str().unwrap()).unwrap();
        assert_eq!(body["icon"], base64(&[1, 2, 3]));
        assert_eq!(body["body"], "Bee is online");
        assert!(ovrt_messages(false, false, "a", "b", &[]).is_empty());
    }

    #[test]
    fn upstream_202_toast_text_is_escaped() {
        let xml = toast_xml("A & B", "<it's>", None);
        assert!(xml.contains("<binding template=\"ToastGeneric\">"));
        assert!(xml.contains("<text>A &amp; B</text><text>&lt;it&apos;s&gt;</text>"));
        assert!(!toast_xml("t", "", None).contains("<text></text>"));
    }
}
