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
    use std::io::{Error, ErrorKind};
    use std::process::Stdio;
    command.kill_on_drop(true).stdout(Stdio::null()).stderr(Stdio::null());
    #[cfg(windows)]
    command.creation_flags(0x0800_0000);
    let status = tokio::time::timeout(limit, command.status())
        .await
        .map_err(|_| Error::new(ErrorKind::TimedOut, "notification helper timed out"))??;
    if status.success() { Ok(()) } else { Err(Error::other(format!("notification helper {status}"))) }
}

#[cfg(windows)]
fn powershell(script: &str) -> tokio::process::Command {
    let mut command = tokio::process::Command::new("powershell.exe");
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

async fn speak(text: &str) -> std::io::Result<()> {
    // Serialize speech so a burst of notifications cannot talk over itself.
    static VOICE: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());
    let _voice = VOICE.lock().await;
    #[cfg(windows)]
    let mut command = {
        // SVSFIsNotXML keeps names and messages literal.
        let mut cmd = powershell("$v = New-Object -ComObject SAPI.SpVoice; $v.Speak($env:VRCXD_SPEECH, 16)");
        cmd.env("VRCXD_SPEECH", text);
        cmd
    };
    #[cfg(not(windows))]
    let mut command = {
        let mut cmd = tokio::process::Command::new("spd-say");
        cmd.args(["--wait", "--", text]);
        cmd
    };
    helper(&mut command, Duration::from_secs(30)).await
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

async fn chime(volume: u32) -> std::io::Result<()> {
    let wav = chime_wav(volume);
    #[cfg(windows)]
    {
        let mut cmd = powershell(
            "$s = [IO.MemoryStream]::new([Convert]::FromBase64String($env:VRCXD_CHIME)); [Media.SoundPlayer]::new($s).PlaySync()",
        );
        helper(cmd.env("VRCXD_CHIME", base64(&wav)), Duration::from_secs(6)).await
    }
    #[cfg(not(windows))]
    {
        use tokio::io::AsyncWriteExt;
        let mut child =
            tokio::process::Command::new("paplay").kill_on_drop(true).stdin(std::process::Stdio::piped()).spawn()?;
        tokio::time::timeout(Duration::from_secs(6), async {
            child.stdin.take().unwrap().write_all(&wav).await?;
            if child.wait().await?.success() { Ok(()) } else { Err(std::io::Error::other("paplay failed")) }
        })
        .await?
    }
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
    let (desktop, speech, alarm) =
        tokio::join!(toast, async { if n.speech.is_empty() { Ok(()) } else { speak(&n.speech).await } }, async {
            if n.chime && n.alarm_volume > 0 { chime(n.alarm_volume).await } else { Ok(()) }
        });
    for (channel, result) in [("desktop", desktop), ("speech", speech), ("alarm", alarm)] {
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

    #[tokio::test]
    async fn helper_reports_failure_and_bounds_a_stalled_child() {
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
