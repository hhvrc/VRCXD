//! Only a locally enabled speech worker receives the assistant's reply text.
use super::Options;
use crate::{
    actions::notify,
    update::{Auth, request},
};
use std::time::Duration;

pub(super) fn spoken_error(reason: &str) -> bool {
    matches!(
        reason,
        super::training::RECOGNITION_UNAVAILABLE
            | super::training::RECOGNITION_TIMEOUT
            | "I couldn't get an answer from the voice worker."
            | "VRChat is closed. Say launch VRChat to start the game."
            | "VRChat is already running."
            | "No suitable options available."
            | "This friend is no longer in a joinable instance."
            | "No option selected."
            | "No matching writable toggle on this avatar."
            | "Direct toggles are disabled in safe avatar mode."
            | "Too many matching switches. Say a more specific name."
            | "Avatar changed."
            | "Toggle changed. Try again."
            | "No matching writable slider on this avatar."
            | "More than one slider matches. Nothing changed."
            | "Direct sliders are disabled in safe avatar mode."
            | "Could not send OSC."
            | "OSC unavailable."
            | "Camera control unavailable. Open your camera first."
            | "Camera controls unavailable."
            | "Height scaling is unavailable."
            | "Game or avatar changed. Try again."
            | "Game, avatar or safety rule changed."
            | "Nothing to undo."
            | "Enable OSC in one running game."
            | "Outfit could not be confirmed. Check OSC."
            | "Could not start VRChat. Check the launch settings."
    )
}

/// Speaks an answer once: the audio that came with it, or else as any other reply.
pub(super) async fn reply(o: &Options, message: &str, audio: Option<Vec<u8>>) -> bool {
    match audio.filter(|_| o.heart_voice).and_then(|pcm| wave(&pcm)) {
        // What cannot be played here would not be played from /v1/speak either.
        Some(audio) => {
            if notify::play(audio).await.is_err() {
                tracing::warn!("Voice reply could not be played. The message is in the tray.");
                return false;
            }
            true
        }
        None => play_text(o, message).await,
    }
}

pub(super) async fn say(o: &Options, message: &str) {
    play_text(o, message).await;
}
async fn play_text(o: &Options, message: &str) -> bool {
    if !o.heart_voice {
        return notify::speak(message, "").await.is_ok();
    }
    let body = serde_json::json!({"voice":"af_heart","text":message.chars().take(360).collect::<String>()});
    let data = body.to_string();
    let reply = tokio::time::timeout(
        Duration::from_secs(12),
        request(&o.worker, "v1/speak", Auth::Voice(&o.token), Some(&data), MAX),
    )
    .await;
    if let Ok(Ok(pcm)) = reply
        && let Some(audio) = wave(&pcm)
        && notify::play(audio).await.is_ok()
    {
        return true;
    }
    tracing::warn!("Voice reply unavailable. The message is in the tray.");
    false
}

pub(super) const MAX: usize = 24000 * 2 * 35;
pub(super) fn playable(pcm: &[u8]) -> bool {
    !pcm.is_empty() && pcm.len() <= MAX && pcm.len().is_multiple_of(2)
}
// Construct the header locally so the worker can only supply mono signed 16-bit PCM.
fn wave(pcm: &[u8]) -> Option<Vec<u8>> {
    if !playable(pcm) {
        return None;
    }
    let n = pcm.len() as u32;
    let mut wav = b"RIFF".to_vec();
    wav.extend((36 + n).to_le_bytes());
    wav.extend(b"WAVEfmt \x10\0\0\0\x01\0\x01\0");
    wav.extend(24000u32.to_le_bytes());
    wav.extend(48000u32.to_le_bytes());
    wav.extend(b"\x02\0\x10\0data");
    wav.extend(n.to_le_bytes());
    wav.extend(pcm);
    Some(wav)
}

#[test]
fn startup_and_loading_are_silent() {
    for msg in [
        "Waiting for VRCXD to verify the current world.",
        "Could not reach the VRCXD voice service.",
        "No speech detected.",
        "No speech recognized.",
        "Connect exactly one game in a room.",
    ] {
        assert!(!spoken_error(msg));
    }
}
#[test]
fn heart_audio_is_bounded_and_has_a_fixed_format() {
    assert!(wave(&[]).is_none());
    assert!(wave(&[1]).is_none());
    assert!(wave(&vec![0; MAX + 2]).is_none());
    let wav = wave(&[1, 2, 3, 4]).unwrap();
    assert_eq!(&wav[24..28], &24000u32.to_le_bytes());
    assert_eq!(&wav[44..], &[1, 2, 3, 4]);
}
