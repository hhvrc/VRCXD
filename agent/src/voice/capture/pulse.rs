//! The microphone on Linux: `parec`, which PulseAudio brings and PipeWire's PulseAudio server
//! answers too, so the agent links no sound library.

use std::io::{ErrorKind, Read, Write};
use std::os::fd::AsRawFd;
use std::process::{Child, ChildStdout, Command, Stdio};

use super::{CaptureError, Microphone, READ_WAIT, SAMPLE_RATE, chime_samples};

pub(super) fn names() -> Vec<String> {
    let Ok(out) = Command::new("pactl").args(["list", "short", "sources"]).output() else { return Vec::new() };
    String::from_utf8_lossy(&out.stdout)
        .lines()
        .filter_map(|line| line.split_whitespace().nth(1))
        .filter(|name| !name.ends_with(".monitor"))
        .map(str::to_owned)
        .collect()
}

pub(super) struct Mic {
    child: Child,
    output: ChildStdout,
    /// The first half of a sample whose second half has not arrived.
    half: Option<u8>,
    /// What it means when parec ends: it does so at once when its source is not there.
    ended: CaptureError,
}

fn stream(program: &str) -> Command {
    let mut command = Command::new(program);
    command.args(["--raw", "--format=s16le", "--channels=1", "--client-name=VRCXD agent"]);
    command.arg(format!("--rate={SAMPLE_RATE}"));
    command.stderr(Stdio::null());
    command
}

fn recorder(name: &str) -> Command {
    let mut command = stream("parec");
    command.arg(format!("--latency-msec={}", READ_WAIT.as_millis()));
    if !name.is_empty() {
        // One argument, so a name cannot be read as another option.
        command.arg(format!("--device={name}"));
    }
    command.stdin(Stdio::null()).stdout(Stdio::piped());
    command
}

impl Mic {
    pub(super) fn open(name: &str) -> Result<Self, CaptureError> {
        let ended = if name.is_empty() { CaptureError::Lost } else { CaptureError::NotFound };
        Self::spawn(&mut recorder(name), ended)
    }

    fn spawn(command: &mut Command, ended: CaptureError) -> Result<Self, CaptureError> {
        let mut child = command.spawn().map_err(|_| CaptureError::Unavailable)?;
        let output = child.stdout.take().ok_or(CaptureError::Unavailable)?;
        Ok(Self { child, output, half: None, ended })
    }
}

impl Drop for Mic {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

impl Microphone for Mic {
    fn read(&mut self) -> Result<Vec<i16>, CaptureError> {
        let mut ready = libc::pollfd { fd: self.output.as_raw_fd(), events: libc::POLLIN, revents: 0 };
        // SAFETY: one pollfd, alive for the call. An interrupted wait is one without audio.
        if unsafe { libc::poll(&mut ready, 1, READ_WAIT.as_millis() as libc::c_int) } <= 0 {
            return Ok(Vec::new());
        }
        let mut buffer = [0; 8192];
        let count = match self.output.read(&mut buffer) {
            Ok(0) => return Err(self.ended),
            Ok(count) => count,
            Err(error) if error.kind() == ErrorKind::Interrupted => return Ok(Vec::new()),
            Err(_) => return Err(CaptureError::Lost),
        };
        self.ended = CaptureError::Lost;
        let mut bytes: Vec<u8> = self.half.take().into_iter().collect();
        bytes.extend_from_slice(&buffer[..count]);
        let (samples, rest) = bytes.as_chunks::<2>();
        self.half = rest.first().copied();
        Ok(samples.iter().map(|&sample| i16::from_le_bytes(sample)).collect())
    }
}

#[derive(Default)]
pub(super) struct Chime(Option<Child>);

impl Chime {
    pub(super) fn play(&mut self) {
        self.stop();
        let mut command = stream("pacat");
        let Ok(mut child) = command.stdin(Stdio::piped()).stdout(Stdio::null()).spawn() else { return };
        if let Some(mut input) = child.stdin.take() {
            let bytes: Vec<u8> = chime_samples().iter().flat_map(|sample| sample.to_le_bytes()).collect();
            // It fits the pipe's buffer, so this does not wait for the sound.
            let _ = input.write_all(&bytes);
        }
        self.0 = Some(child);
    }

    fn stop(&mut self) {
        if let Some(mut child) = self.0.take() {
            let _ = child.kill();
            let _ = child.wait();
        }
    }
}

impl Drop for Chime {
    fn drop(&mut self) {
        self.stop();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn shell(script: &str) -> Mic {
        Mic::spawn(Command::new("sh").args(["-c", script]).stdout(Stdio::piped()), CaptureError::NotFound).unwrap()
    }

    #[test]
    fn a_sample_split_between_reads_is_put_together() {
        let mut mic = shell(r"printf '\001\000\002'; sleep 0.2; printf '\000\003\000'");
        let mut samples = Vec::new();
        let end = loop {
            match mic.read() {
                Ok(read) => samples.extend(read),
                Err(error) => break error,
            }
        };
        assert_eq!((samples, end), (vec![1, 2, 3], CaptureError::Lost));
    }

    #[test]
    fn a_source_that_ends_without_audio_was_not_there() {
        let mut mic = shell("exit 1");
        // A poll can time out before the shell runs. Only EOF means the device was missing.
        assert_eq!(mic.child.wait().unwrap().code(), Some(1));
        assert_eq!(mic.read(), Err(CaptureError::NotFound));
    }

    #[test]
    fn a_silent_recorder_does_not_block_and_is_ended() {
        let mut mic = shell("exec sleep 60");
        assert_eq!(mic.read(), Ok(vec![]));
        let started = std::time::Instant::now();
        drop(mic);
        assert!(started.elapsed().as_secs() < 5);
    }

    #[test]
    fn a_microphone_name_is_one_argument() {
        let args: Vec<_> = recorder("--volume=0").get_args().map(|arg| arg.to_string_lossy().into_owned()).collect();
        assert_eq!(args.last().unwrap(), "--device=--volume=0");
        assert!(!recorder("").get_args().any(|arg| arg.to_string_lossy().starts_with("--device")));
    }
}
