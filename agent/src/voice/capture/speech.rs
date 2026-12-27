//! Windows desktop speech has a local grammar recognizer. Feed it only the selected
//! microphone's idle PCM so it never owns a second input or uploads wake audio.
use super::CaptureError;
use base64::{Engine, engine::general_purpose::STANDARD};
use std::{
    io::{BufRead, BufReader, Write},
    os::windows::process::CommandExt,
    process::{Child, Command, Stdio},
    sync::mpsc::{self, Receiver, SyncSender},
    time::{Duration, Instant},
};

pub(super) struct Speech {
    child: Child,
    input: SyncSender<Vec<u8>>,
    scores: Receiver<(Instant, f32, Vec<u8>)>,
    since: Instant,
    pub(super) command: Vec<u8>,
}

impl Drop for Speech {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

impl Speech {
    pub(super) fn load(word: &str) -> Result<Self, CaptureError> {
        if word.is_empty() || word.len() > 32 || !word.bytes().all(|c| c.is_ascii_alphabetic()) {
            return Err(CaptureError::WakeModel);
        }
        let script: Vec<u8> = include_str!("speech.ps1").encode_utf16().flat_map(u16::to_le_bytes).collect();
        let shell = std::path::PathBuf::from(std::env::var_os("SystemRoot").ok_or(CaptureError::WakeModel)?)
            .join(r"System32\WindowsPowerShell\v1.0\powershell.exe");
        let mut child = Command::new(shell)
            .args(["-NoProfile", "-NonInteractive", "-EncodedCommand", &STANDARD.encode(script)])
            .env("VRCXD_WAKE", word)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .creation_flags(0x08000000)
            .spawn()
            .map_err(|_| CaptureError::WakeModel)?;
        let mut pipe = child.stdin.take().unwrap();
        let output = child.stdout.take().unwrap();
        let (input, frames) = mpsc::sync_channel::<Vec<u8>>(24);
        let (tx, scores) = mpsc::channel();
        let (ready, started) = mpsc::channel();
        let detector = Self { child, input, scores, command: vec![], since: Instant::now() };
        std::thread::Builder::new()
            .name("wake-result".into())
            .spawn(move || {
                let mut lines = BufReader::new(output).lines().map_while(Result::ok);
                if lines.next().as_deref() != Some("ready") || ready.send(()).is_err() {
                    return;
                }
                for line in lines {
                    if let Some((score, clip)) = parse(&line)
                        && tx.send((Instant::now(), score, clip)).is_err()
                    {
                        break;
                    }
                }
            })
            .map_err(|_| CaptureError::WakeModel)?;
        started.recv_timeout(Duration::from_secs(10)).map_err(|_| CaptureError::WakeModel)?;
        // A stalled recognizer must never block the tray's microphone-off switch.
        std::thread::Builder::new()
            .name("wake-pcm".into())
            .spawn(move || {
                for frame in frames {
                    if pipe.write_all(&frame).is_err() {
                        break;
                    }
                }
            })
            .map_err(|_| CaptureError::WakeModel)?;
        Ok(detector)
    }

    pub(super) fn score(&mut self, audio: &[i16]) -> Result<f32, CaptureError> {
        let frame = audio.iter().flat_map(|s| s.to_le_bytes()).collect();
        self.input.try_send(frame).map_err(|_| CaptureError::WakeModel)?;
        let mut best = 0.0;
        self.command.clear();
        for (at, score, clip) in self.scores.try_iter() {
            if at >= self.since && at.elapsed() < Duration::from_secs(1) && score > best {
                best = score;
                self.command = clip;
            }
        }
        Ok(best)
    }

    pub(super) fn reset(&mut self) {
        self.since = Instant::now();
    }
}

fn parse(line: &str) -> Option<(f32, Vec<u8>)> {
    let (confidence, data) = line.split_once('|').unwrap_or((line, ""));
    let score = confidence.parse().ok()?;
    let clip = STANDARD.decode(data).ok()?;
    ((0.0..=1.0).contains(&score) && clip.len() <= 256000 && clip.len().is_multiple_of(2)).then_some((score, clip))
}

#[test]
fn wake_result_only_accepts_bounded_pcm() {
    assert_eq!(parse("0.9"), Some((0.9, vec![])));
    assert_eq!(parse("0.8|AQI="), Some((0.8, vec![1, 2])));
    assert!(parse("1|AQ==").is_none());
    assert!(parse("NaN").is_none());
    assert!(parse(&format!("1|{}", STANDARD.encode(vec![0; 256002]))).is_none());
}
