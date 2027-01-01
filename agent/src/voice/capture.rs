//! The microphone half of voice control. It is off until `voice` says otherwise: the microphone is
//! open only while a wake word is listened for or a command is being spoken, and closed otherwise.
//! Audio stays in memory; only finished commands leave this module.

mod calibration;
mod inputs;
pub(super) use inputs::headset;
mod segment;
#[cfg(windows)]
mod speech;
mod wake;

#[cfg(not(windows))]
#[path = "capture/pulse.rs"]
mod device;
#[cfg(windows)]
#[path = "capture/wasapi.rs"]
mod device;

use std::time::{Duration, Instant};

use tokio::sync::{mpsc, watch};
use tracing::{debug, warn};

use segment::{NoiseFloor, Segmenter, Step};

pub(super) fn validate_model(config: &CaptureConfig) -> Result<(), &'static str> {
    wake::Model::load(&config.wake_model, config.threshold).map(|_| ()).map_err(CaptureError::message)
}

pub(super) fn microphones() -> Vec<String> {
    device::names()
}

/// What is captured: 16 kHz, one channel, signed 16-bit.
const SAMPLE_RATE: u32 = 16_000;
/// The longest a read of the microphone waits for audio, and so the longest a control waits.
const READ_WAIT: Duration = Duration::from_millis(50);
/// Reads without any audio before the microphone counts as gone: about five seconds.
const STALLED_READS: u32 = 100;
/// How long wake word listening waits after an error before it opens the microphone again.
const RETRY: Duration = Duration::from_secs(if cfg!(test) { 0 } else { 15 });
/// The longest sample that is recorded, in seconds.
const LONGEST_SAMPLE: u32 = 30;
/// How much longer than its length a sample may take before the microphone counts as gone.
const SAMPLE_GRACE: Duration = Duration::from_secs(5);

#[derive(Clone, Debug, serde::Deserialize, serde::Serialize)]
#[serde(rename_all = "camelCase", default)]
pub(super) struct CaptureConfig {
    /// Empty for the system's default microphone. On Windows an endpoint id or its exact name, on
    /// Linux a PulseAudio source name. One that is missing is an error, never another microphone.
    pub(super) microphone: String,
    pub(super) second_microphone: String,
    pub(super) input_mode: inputs::Mode,
    pub(super) secondary_noise_floor: f32,
    /// A local LiveKit model, speech:Word on Windows, or empty for push-to-talk only.
    pub(super) wake_model: String,
    /// The wake word score, 0 to 1, that starts a command.
    pub(super) threshold: f32,
    /// The silence that ends a command, held to 300 to 3000 ms.
    pub(super) silence_ms: u32,
    /// Whether a heard wake word is answered with a short sound.
    pub(super) chime: bool,
    /// How loud this microphone's room is when nobody speaks, as calibration measured it, held to
    /// 10 to 1000. Listening starts from it and follows the room from there.
    pub(super) noise_floor: f32,
}

impl Default for CaptureConfig {
    fn default() -> Self {
        Self {
            microphone: String::new(),
            second_microphone: String::new(),
            input_mode: inputs::Mode::Manual,
            secondary_noise_floor: 60.0,
            wake_model: String::new(),
            threshold: 0.5,
            silence_ms: 800,
            chime: true,
            noise_floor: NoiseFloor::default().level(),
        }
    }
}

/// What `voice` asks of the capture thread. A watch keeps only the newest value, so each one means
/// the same whatever it replaced.
#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) enum Control {
    /// Drop any command being spoken and close the microphone.
    Disabled,
    /// Drop any command being spoken and wait for the wake word. Without a model the microphone
    /// stays closed.
    Listen,
    /// Drop any command being spoken and take one now, without a wake word. Then wait for the wake
    /// word again if that was going on before.
    Push,
    Followup,
    /// Drop any command being spoken and return.
    Stop,
}

/// Why audio stopped. The texts are fixed: what the system or the model says may hold device
/// names and paths, which are neither logged nor shown.
#[derive(Clone, Copy, Debug, PartialEq)]
enum CaptureError {
    Unavailable,
    NotFound,
    Lost,
    WakeModel,
}

impl CaptureError {
    fn message(self) -> &'static str {
        match self {
            Self::Unavailable if cfg!(windows) => {
                "Voice control could not open the microphone. Check Windows' microphone privacy settings."
            }
            Self::Unavailable => "Voice control could not open the microphone. Check that parec is installed.",
            Self::NotFound => "The microphone chosen for voice control was not found.",
            Self::Lost => "Voice control lost the microphone.",
            Self::WakeModel => "The wake word model could not be used. Push-to-talk still works.",
        }
    }
}

const BUSY: &str = "Voice control is still busy with the last command.";
const SAMPLE_LENGTH: &str = "A microphone sample is 1 to 30 seconds long.";

trait Microphone {
    /// The samples that arrived, after waiting for at most about `READ_WAIT`; empty when there were none.
    fn read(&mut self) -> Result<Vec<i16>, CaptureError>;
}

trait WakeWord {
    fn command(&mut self) -> Vec<u8> {
        vec![]
    }
    fn heard(&mut self, audio: &[i16]) -> Result<bool, CaptureError>;
    /// How much the audio so far sounds like the wake word, 0 to 1, whatever the threshold is.
    fn score(&mut self, audio: &[i16]) -> Result<f32, CaptureError>;
    /// Forgets the audio so far, which does not lead up to what comes next.
    fn reset(&mut self) -> Result<(), CaptureError>;
}

/// Everything outside this module that capture touches, so tests run without a sound device.
trait Host {
    type Mic: Microphone;
    type Wake: WakeWord;
    /// Opens the microphone; dropping it closes it.
    fn open(&mut self, name: &str) -> Result<Self::Mic, CaptureError>;
    fn load_wake(&mut self, config: &CaptureConfig) -> Result<Self::Wake, CaptureError>;
    /// Starts the wake sound without waiting for it to end.
    fn chime(&mut self);
    fn report(&mut self, message: &'static str);
}

#[derive(Default)]
struct Pc {
    config: CaptureConfig,
    chime: device::Chime,
}

impl Host for Pc {
    type Mic = inputs::Inputs;
    type Wake = wake::Model;

    fn open(&mut self, name: &str) -> Result<Self::Mic, CaptureError> {
        inputs::Inputs::open(name, &self.config)
    }

    fn load_wake(&mut self, config: &CaptureConfig) -> Result<wake::Model, CaptureError> {
        wake::Model::load(&config.wake_model, config.threshold)
    }

    fn chime(&mut self) {
        self.chime.play();
    }

    fn report(&mut self, message: &'static str) {
        super::feedback(message);
    }
}

/// Runs until `Control::Stop`, or until the other end of either channel is gone. It blocks, so it
/// needs a thread of its own, outside any tokio runtime.
///
/// An utterance sends an empty clip when it starts and, when a command was spoken, its audio when
/// it ends (16 kHz mono s16le, at most 8 seconds). One that was cancelled, or in which nobody spoke,
/// sends nothing more, so a start replaces the one before it.
pub(super) fn run(config: CaptureConfig, control: watch::Receiver<Control>, clips: mpsc::Sender<Vec<u8>>) {
    drive(&config, control, &clips, &mut Pc { config: config.clone(), ..Pc::default() });
}

/// Records exactly `seconds` of the configured microphone (16 kHz mono) for calibration, and closes
/// it. It blocks for that long, and gives up when the microphone stops bringing audio.
pub(super) fn sample(config: &CaptureConfig, seconds: u32) -> Result<Vec<i16>, &'static str> {
    record(config, seconds, &mut Pc::default())
}

/// The config with the noise floor, the silence that ends a command and, when a wake word model is
/// configured, its threshold, as the samples say this microphone and voice need them. `quiet` is
/// about 3 seconds of the room with nobody speaking; `speech` is three samples of about 4 seconds,
/// in each of which the wake phrase is said once, or a command when there is no model. Samples
/// that cannot be relied on are refused, with what to do about it. The model is loaded and run
/// here, so this blocks for a while.
pub(super) fn calibrate(
    config: &CaptureConfig,
    quiet: &[i16],
    speech: &[Vec<i16>],
    ordinary: &[Vec<i16>],
) -> Result<CaptureConfig, &'static str> {
    calibration::calibrate(config, quiet, speech, ordinary, || Pc::default().load_wake(config))
}

fn record<H: Host>(config: &CaptureConfig, seconds: u32, host: &mut H) -> Result<Vec<i16>, &'static str> {
    if !(1..=LONGEST_SAMPLE).contains(&seconds) {
        return Err(SAMPLE_LENGTH);
    }
    let wanted = (seconds * SAMPLE_RATE) as usize;
    let mut mic = host.open(&config.microphone).map_err(CaptureError::message)?;
    let deadline = Instant::now() + Duration::from_secs(seconds.into()) + SAMPLE_GRACE;
    let mut audio = Vec::with_capacity(wanted);
    let mut stalled = 0;
    while audio.len() < wanted {
        if super::configured() && !super::enabled() {
            return Err("Microphone disabled in the tray.");
        }
        let read = mic.read().map_err(CaptureError::message)?;
        stalled = if read.is_empty() { stalled + 1 } else { 0 };
        // A microphone that brings a little now and then never fills the sample either.
        if stalled >= STALLED_READS || Instant::now() > deadline {
            return Err(CaptureError::Lost.message());
        }
        audio.extend_from_slice(&read);
    }
    audio.truncate(wanted);
    Ok(audio)
}

fn drive<H: Host>(
    config: &CaptureConfig,
    mut control: watch::Receiver<Control>,
    clips: &mpsc::Sender<Vec<u8>>,
    host: &mut H,
) {
    let Ok(waiter) = tokio::runtime::Builder::new_current_thread().enable_time().build() else {
        host.report(CaptureError::Unavailable.message());
        return;
    };
    let mut mic: Option<H::Mic> = None;
    let mut wake: Option<H::Wake> = None;
    let mut wake_usable = !config.wake_model.is_empty();
    let mut listening = false;
    let mut followup = false;
    let mut utterance: Option<Segmenter> = None;
    let mut noise = NoiseFloor::new(config.noise_floor);
    // The first value counts too, and so does one that waiting has already marked as seen.
    let mut unseen = true;
    // The model has to forget what it heard before a gap in the audio it is given.
    let mut wake_stale = true;
    let mut stalled = 0;
    let mut retry_at: Option<Instant> = None;
    let mut reported = false;

    loop {
        // Read before looking at the control, so a cancel also covers the audio just read.
        let read = mic.as_mut().map(H::Mic::read);

        let Ok(changed) = control.has_changed() else { return };
        if changed || unseen {
            unseen = false;
            let asked = *control.borrow_and_update();
            followup = asked == Control::Followup;
            match asked {
                Control::Stop => return,
                Control::Disabled | Control::Listen => {
                    listening = asked == Control::Listen;
                    if !listening && config.wake_model.starts_with("speech:") {
                        wake = None;
                        wake_usable = true;
                    }
                    utterance = None;
                    wake_stale = true;
                }
                // A follow-up never emits the empty start marker used to arm game commands.
                Control::Followup => {
                    listening = false;
                    let mut ignore = Duration::from_millis(160);
                    if config.chime {
                        host.chime();
                        ignore += CHIME_LENGTH;
                    }
                    utterance = Some(Segmenter::continuation(noise, config.silence_ms, ignore));
                }
                Control::Push => match begin(clips) {
                    Begin::Started => utterance = Some(Segmenter::new(noise, config.silence_ms, Duration::ZERO)),
                    Begin::Busy => {
                        utterance = None;
                        wake_stale = true;
                        host.report(BUSY);
                    }
                    Begin::Closed => return,
                },
            }
            retry_at = None;
            reported = false;
        }

        let waking = listening && wake_usable;
        let now = Instant::now();
        let retry_in = retry_at.filter(|&at| waking && at > now).map(|at| at - now);
        if utterance.is_none() && (!waking || retry_in.is_some()) {
            if mic.take().is_some() {
                debug!("microphone closed");
            }
            let waited = waiter.block_on(async {
                match retry_in {
                    Some(wait) => tokio::time::timeout(wait, control.changed()).await.ok(),
                    None => Some(control.changed().await),
                }
            });
            match waited {
                Some(Ok(())) => unseen = true,
                Some(Err(_)) => return,
                None => {}
            }
            continue;
        }

        if utterance.is_none() && wake.is_none() {
            // Loading takes a while, so the microphone is not held open through it.
            mic = None;
            match host.load_wake(config) {
                Ok(model) => wake = Some(model),
                Err(error) => {
                    wake_usable = false;
                    fail(host, error, &mut reported);
                }
            }
            continue;
        }

        let result = match read {
            None => host.open(&config.microphone).map(|opened| {
                debug!("microphone open");
                mic = Some(opened);
                stalled = 0;
                wake_stale = true;
                Vec::new()
            }),
            Some(Ok(audio)) if audio.is_empty() => {
                stalled += 1;
                if stalled >= STALLED_READS { Err(CaptureError::Lost) } else { Ok(audio) }
            }
            Some(read) => read,
        };
        let audio = match result {
            Ok(audio) if audio.is_empty() => continue,
            Ok(audio) => audio,
            Err(error) => {
                mic = None;
                utterance = None;
                retry_at = Some(Instant::now() + RETRY);
                fail(host, error, &mut reported);
                continue;
            }
        };
        stalled = 0;
        reported = false;

        if let Some(current) = &mut utterance {
            let step = current.push(&audio);
            if step == Step::Recording {
                continue;
            }
            noise = current.noise();
            utterance = None;
            wake_stale = true;
            if !waking {
                mic = None;
                debug!("microphone closed");
            }
            // A single byte cannot be signed 16-bit audio or the empty command start marker.
            if followup && matches!(step, Step::Nothing) {
                let _ = clips.try_send(vec![0]);
            }
            if let Step::Command(samples) = step {
                let clip = samples.iter().flat_map(|sample| sample.to_le_bytes()).collect();
                match clips.try_send(clip) {
                    Ok(()) => {}
                    Err(mpsc::error::TrySendError::Full(_)) => host.report(BUSY),
                    Err(mpsc::error::TrySendError::Closed(_)) => return,
                }
            }
        } else if let Some(model) = &mut wake {
            noise.observe(&audio);
            let reset = if std::mem::take(&mut wake_stale) { model.reset() } else { Ok(()) };
            match reset.and_then(|()| model.heard(&audio)) {
                Ok(false) => {}
                Ok(true) => match begin(clips) {
                    Begin::Started => {
                        // The end of the wake word and the sound itself are not the command.
                        let mut ignored = Duration::from_millis(100);
                        if config.chime {
                            host.chime();
                            ignored += CHIME_LENGTH;
                        }
                        let inline = model.command();
                        if inline.is_empty() {
                            utterance = Some(Segmenter::new(noise, config.silence_ms, ignored));
                        } else {
                            wake_stale = true;
                            if clips.try_send(inline).is_err() {
                                host.report(BUSY);
                            }
                        }
                    }
                    Begin::Busy => {
                        wake_stale = true;
                        host.report(BUSY);
                    }
                    Begin::Closed => return,
                },
                Err(error) => {
                    // A desktop speech process can exit during suspend or a device change.
                    wake_usable = config.wake_model.starts_with("speech:");
                    wake = None;
                    retry_at = Some(Instant::now() + RETRY);
                    fail(host, error, &mut reported);
                }
            }
        }
    }
}

enum Begin {
    Started,
    Busy,
    Closed,
}

/// Says that an utterance starts, before the microphone opens for it and before the chime, so
/// `voice` can note what the game shows ahead of the command. When that cannot be said, there is
/// no utterance.
fn begin(clips: &mpsc::Sender<Vec<u8>>) -> Begin {
    match clips.try_send(Vec::new()) {
        Ok(()) => Begin::Started,
        Err(mpsc::error::TrySendError::Full(_)) => Begin::Busy,
        Err(mpsc::error::TrySendError::Closed(_)) => Begin::Closed,
    }
}

/// Reports an error once, not again at every retry; audio or a new control makes the next one news.
fn fail<H: Host>(host: &mut H, error: CaptureError, reported: &mut bool) {
    if !std::mem::replace(reported, true) {
        warn!("{}", error.message());
        host.report(error.message());
    }
}

const CHIME_LENGTH: Duration = Duration::from_millis(180);

/// Two rising tones as samples at `SAMPLE_RATE`, quiet enough for a headset.
fn chime_samples() -> Vec<i16> {
    let count = SAMPLE_RATE as usize * CHIME_LENGTH.as_millis() as usize / 1000;
    let half = count / 2;
    (0..count)
        .map(|i| {
            let hertz = if i < half { 660.0 } else { 880.0 };
            let phase = i as f32 * std::f32::consts::TAU * hertz / SAMPLE_RATE as f32;
            // Each tone rises and falls, so neither starts nor ends with a click.
            let swell = ((i % half) as f32 / half as f32 * std::f32::consts::PI).sin();
            (phase.sin() * swell * 5000.0) as i16
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use std::cell::RefCell;
    use std::collections::VecDeque;
    use std::rc::Rc;

    use super::*;

    /// 50 ms, what one read brings.
    const CHUNK: usize = 800;
    /// A chunk of nothing but this value is the wake word.
    const WAKE: i16 = 12345;

    /// What one read of the microphone does.
    enum Act {
        Audio(Vec<i16>),
        /// Changes the control while speech arrives.
        Send(Control),
        Fail,
    }

    struct World {
        script: VecDeque<Act>,
        /// Dropped when the script is over, which ends the run.
        control: Option<watch::Sender<Control>>,
        log: Vec<String>,
        open: bool,
        open_errors: u32,
        load_error: bool,
    }

    #[derive(Clone)]
    struct FakePc(Rc<RefCell<World>>);
    struct FakeMic(Rc<RefCell<World>>);
    struct FakeWake(Rc<RefCell<World>>);

    impl Host for FakePc {
        type Mic = FakeMic;
        type Wake = FakeWake;

        fn open(&mut self, name: &str) -> Result<FakeMic, CaptureError> {
            assert_eq!(name, "mic");
            let mut world = self.0.borrow_mut();
            assert!(!world.open, "the microphone was opened twice");
            if world.open_errors > 0 {
                world.open_errors -= 1;
                return Err(CaptureError::Unavailable);
            }
            world.open = true;
            world.log.push("open".into());
            Ok(FakeMic(self.0.clone()))
        }

        fn load_wake(&mut self, _: &CaptureConfig) -> Result<FakeWake, CaptureError> {
            let mut world = self.0.borrow_mut();
            assert!(!world.open, "the model was loaded with the microphone open");
            world.log.push("load".into());
            if world.load_error { Err(CaptureError::WakeModel) } else { Ok(FakeWake(self.0.clone())) }
        }

        fn chime(&mut self) {
            self.0.borrow_mut().log.push("chime".into());
        }

        fn report(&mut self, message: &'static str) {
            self.0.borrow_mut().log.push(format!("report {message}"));
        }
    }

    impl Drop for FakeMic {
        fn drop(&mut self) {
            let mut world = self.0.borrow_mut();
            world.open = false;
            world.log.push("close".into());
        }
    }

    impl Microphone for FakeMic {
        fn read(&mut self) -> Result<Vec<i16>, CaptureError> {
            let mut world = self.0.borrow_mut();
            match world.script.pop_front() {
                Some(Act::Audio(audio)) => Ok(audio),
                Some(Act::Send(value)) => {
                    world.control.as_ref().unwrap().send(value).unwrap();
                    Ok(loud())
                }
                Some(Act::Fail) => Err(CaptureError::Lost),
                None => {
                    world.control = None;
                    Ok(Vec::new())
                }
            }
        }
    }

    impl WakeWord for FakeWake {
        fn heard(&mut self, audio: &[i16]) -> Result<bool, CaptureError> {
            Ok(self.score(audio)? >= 0.5)
        }

        fn score(&mut self, audio: &[i16]) -> Result<f32, CaptureError> {
            Ok(if audio.first() == Some(&WAKE) { 1.0 } else { 0.0 })
        }

        fn reset(&mut self) -> Result<(), CaptureError> {
            self.0.borrow_mut().log.push("reset".into());
            Ok(())
        }
    }

    fn loud() -> Vec<i16> {
        (0..CHUNK).map(|i| if i % 20 < 10 { 4000 } else { -4000 }).collect()
    }

    fn speech(chunks: usize) -> impl Iterator<Item = Act> {
        (0..chunks).map(|_| Act::Audio(loud()))
    }

    fn silence(chunks: usize) -> impl Iterator<Item = Act> {
        (0..chunks).map(|_| Act::Audio(vec![0; CHUNK]))
    }

    fn wake_word() -> impl Iterator<Item = Act> {
        [Act::Audio(vec![WAKE; CHUNK])].into_iter()
    }

    fn command() -> impl Iterator<Item = Act> {
        silence(10).chain(speech(20)).chain(silence(20))
    }

    fn world(script: impl Iterator<Item = Act>) -> World {
        World { script: script.collect(), control: None, log: vec![], open: false, open_errors: 0, load_error: false }
    }

    struct Run {
        world: World,
        clips: Vec<Vec<u8>>,
    }

    impl Run {
        fn count(&self, line: &str) -> usize {
            self.world.log.iter().filter(|logged| logged.starts_with(line)).count()
        }

        /// Whether each clip is the start of an utterance.
        fn starts(&self) -> Vec<bool> {
            self.clips.iter().map(Vec::is_empty).collect()
        }
    }

    /// Runs until the script is over or, when there are `controls`, until the last of them. Each is
    /// sent from another thread after a pause that is long enough for what the script holds.
    fn drive_with(first: Control, model: &str, room: usize, world: World, controls: &'static [Control]) -> Run {
        let config = CaptureConfig { microphone: "mic".into(), wake_model: model.into(), ..Default::default() };
        drive_config(first, &config, room, world, controls)
    }

    fn drive_config(
        first: Control,
        config: &CaptureConfig,
        room: usize,
        mut world: World,
        controls: &'static [Control],
    ) -> Run {
        let (control, control_rx) = watch::channel(first);
        let (clips, mut clips_rx) = mpsc::channel(room);
        let sender = (!controls.is_empty()).then(|| {
            let control = control.clone();
            std::thread::spawn(move || {
                for &value in controls {
                    std::thread::sleep(Duration::from_millis(200));
                    control.send(value).unwrap();
                }
            })
        });
        world.control = Some(control);
        let mut host = FakePc(Rc::new(RefCell::new(world)));
        drive(config, control_rx, &clips, &mut host);
        if let Some(sender) = sender {
            sender.join().unwrap();
        }
        let world = Rc::try_unwrap(host.0).ok().expect("a microphone or model was kept").into_inner();
        assert!(!world.open, "the microphone was left open");
        Run { world, clips: std::iter::from_fn(|| clips_rx.try_recv().ok()).collect() }
    }

    fn run_script(first: Control, script: impl Iterator<Item = Act>) -> Run {
        drive_with(first, "model", 8, world(script), &[])
    }

    #[test]
    fn the_config_has_defaults_for_what_is_left_out() {
        let config: CaptureConfig = serde_json::from_str("{}").unwrap();
        assert_eq!((config.microphone.as_str(), config.wake_model.as_str()), ("", ""));
        assert_eq!((config.threshold, config.silence_ms, config.chime), (0.5, 800, true));
        assert_eq!(config.noise_floor, 60.0);
        let config: CaptureConfig = serde_json::from_str(r#"{"wakeModel":"C:/hey.onnx","silenceMs":500}"#).unwrap();
        assert_eq!((config.wake_model.as_str(), config.silence_ms), ("C:/hey.onnx", 500));
    }

    #[test]
    fn a_calibrated_config_is_written_as_it_is_read() {
        let config = CaptureConfig { wake_model: "C:/hey.onnx".into(), noise_floor: 212.5, ..Default::default() };
        let json = serde_json::to_value(&config).unwrap();
        assert_eq!(json["noiseFloor"], 212.5);
        assert_eq!((&json["wakeModel"], &json["silenceMs"]), (&"C:/hey.onnx".into(), &800.into()));
        let read: CaptureConfig = serde_json::from_value(json).unwrap();
        assert_eq!((read.noise_floor, read.wake_model.as_str()), (212.5, "C:/hey.onnx"));
    }

    /// Six seconds of a hum that is speech to a microphone that was never calibrated.
    fn hum() -> impl Iterator<Item = Act> {
        (0..120).map(|_| Act::Audio((0..CHUNK).map(|i| if i % 20 < 10 { 500 } else { -500 }).collect()))
    }

    fn push_with_floor(noise_floor: f32) -> Run {
        let config = CaptureConfig { microphone: "mic".into(), noise_floor, ..Default::default() };
        drive_config(Control::Push, &config, 8, world(hum()), &[Control::Stop])
    }

    #[test]
    fn listening_starts_from_the_calibrated_noise_floor() {
        // The hum of a loud room is a command until the floor has risen to it, which takes seconds.
        assert_eq!(push_with_floor(60.0).starts(), [true, false]);
        // Calibrated, nobody spoke: the wait for speech runs out after four seconds.
        let run = push_with_floor(400.0);
        assert_eq!(run.starts(), [true]);
        assert_eq!(run.world.script.len(), 40);
    }

    fn record_script(seconds: u32, script: impl Iterator<Item = Act>) -> (Result<Vec<i16>, &'static str>, World) {
        let config = CaptureConfig { microphone: "mic".into(), ..Default::default() };
        let mut host = FakePc(Rc::new(RefCell::new(world(script))));
        let recorded = record(&config, seconds, &mut host);
        let world = Rc::try_unwrap(host.0).ok().expect("the microphone was kept").into_inner();
        assert!(!world.open, "the microphone was left open");
        (recorded, world)
    }

    #[test]
    fn a_sample_is_exactly_as_long_as_asked_and_closes_the_microphone() {
        // Reads of 777 samples fill no second exactly, and one brings nothing.
        let reads = (0..50).map(|_| Act::Audio(vec![7; 777]));
        let (recorded, world) = record_script(2, [Act::Audio(vec![])].into_iter().chain(reads));
        assert_eq!(recorded.unwrap(), vec![7; 32_000]);
        assert_eq!(world.log, ["open", "close"]);
        assert_eq!(world.script.len(), 50 - 32_000usize.div_ceil(777), "the microphone was read after the sample");
    }

    #[test]
    fn a_sample_of_no_or_endless_length_is_refused_without_the_microphone() {
        for seconds in [0, LONGEST_SAMPLE + 1, u32::MAX] {
            let (recorded, world) = record_script(seconds, speech(5));
            assert_eq!(recorded, Err(SAMPLE_LENGTH));
            assert!(world.log.is_empty());
        }
    }

    #[test]
    fn a_sample_fails_when_the_microphone_does() {
        let mut missing = world(speech(40));
        missing.open_errors = 1;
        let mut host = FakePc(Rc::new(RefCell::new(missing)));
        let config = CaptureConfig { microphone: "mic".into(), ..Default::default() };
        assert_eq!(record(&config, 1, &mut host), Err(CaptureError::Unavailable.message()));

        let (recorded, world) = record_script(1, speech(5).chain([Act::Fail]).chain(speech(40)));
        assert_eq!(recorded, Err(CaptureError::Lost.message()));
        assert_eq!(world.log, ["open", "close"]);

        // The script ends and the microphone brings nothing more.
        let (recorded, world) = record_script(1, speech(5));
        assert_eq!(recorded, Err(CaptureError::Lost.message()));
        assert_eq!(world.log, ["open", "close"]);
    }

    #[test]
    fn the_microphone_stays_closed_while_disabled_and_without_a_model() {
        let run = drive_with(Control::Disabled, "model", 8, world(silence(5)), &[Control::Stop]);
        assert!(run.world.log.is_empty());
        let controls = &[Control::Listen, Control::Disabled, Control::Stop];
        let run = drive_with(Control::Disabled, "", 8, world(silence(5)), controls);
        assert!(run.world.log.is_empty());
    }

    #[test]
    fn a_followup_has_no_command_start_marker() {
        let run = drive_with(Control::Followup, "model", 8, world(silence(290)), &[Control::Stop]);
        assert_eq!(run.count("chime"), 1);
        assert_eq!(run.clips, [vec![0]]);
        assert_eq!(run.count("close"), 1);
    }

    #[test]
    fn a_push_takes_one_command_and_closes_the_microphone() {
        let run = drive_with(Control::Push, "model", 8, world(command()), &[Control::Stop]);
        assert_eq!(run.starts(), [true, false]);
        assert!(run.clips[1].len() > 32_000 && run.clips[1].len().is_multiple_of(2));
        assert_eq!(run.world.log, ["open", "close"]);
        // The command ends after 800 of its 1000 ms of silence; the rest is never read.
        assert_eq!(run.world.script.len(), 4);
    }

    #[test]
    fn the_same_push_again_takes_another_command() {
        let script = command().chain(command());
        let run = drive_with(Control::Push, "", 8, world(script), &[Control::Push, Control::Stop]);
        assert_eq!(run.starts(), [true, false, true, false]);
        assert_eq!(run.world.log, ["open", "close", "open", "close"]);
    }

    #[test]
    fn a_push_during_a_command_starts_it_over() {
        let script = wake_word().chain(silence(6)).chain(speech(40)).chain([Act::Send(Control::Push)]);
        let run = run_script(Control::Listen, script.chain(speech(10)).chain(silence(20)));
        assert_eq!(run.starts(), [true, true, false]);
        // 550 ms of speech after the push and 200 ms of silence; none of the 2 seconds before it.
        assert!(run.clips[2].len() <= 800 * 32, "{} bytes", run.clips[2].len());
    }

    #[test]
    fn a_push_while_listening_goes_back_to_listening_without_a_chime() {
        let script = [Act::Send(Control::Push)].into_iter().chain(command()).chain(wake_word()).chain(command());
        let run = run_script(Control::Listen, script);
        assert_eq!(run.starts(), [true, false, true, false]);
        assert_eq!((run.count("open"), run.count("chime")), (1, 1));
    }

    #[test]
    fn the_wake_word_starts_a_command_and_listening_goes_on() {
        let script = silence(3).chain(wake_word()).chain(command()).chain(wake_word()).chain(command());
        let run = run_script(Control::Listen, script);
        assert_eq!(run.starts(), [true, false, true, false]);
        assert_eq!(run.world.log, ["load", "open", "reset", "chime", "reset", "chime", "reset", "close"]);
    }

    #[test]
    fn listen_and_stop_drop_a_command_being_spoken() {
        for cancel in [Control::Listen, Control::Stop] {
            let script = wake_word().chain(silence(10)).chain(speech(20)).chain([Act::Send(cancel)]);
            // Without the cancel this silence would end the command.
            let run = run_script(Control::Listen, script.chain(silence(40)));
            assert_eq!(run.starts(), [true], "{cancel:?}");
        }
    }

    #[test]
    fn disabling_drops_a_command_and_closes_the_microphone() {
        let script = speech(20).chain([Act::Send(Control::Disabled)]).chain(silence(40));
        let run = drive_with(Control::Push, "model", 8, world(script), &[Control::Stop]);
        assert_eq!(run.starts(), [true]);
        assert_eq!(run.world.log, ["open", "close"]);
        assert_eq!(run.world.script.len(), 40, "the microphone was read after it was disabled");
    }

    #[test]
    fn an_utterance_whose_start_cannot_be_sent_does_not_begin() {
        // Room for the first start and its command only.
        let script = wake_word().chain(command()).chain(wake_word()).chain(command());
        let run = drive_with(Control::Listen, "model", 2, world(script), &[]);
        assert_eq!(run.starts(), [true, false]);
        assert_eq!((run.count("chime"), run.count("report")), (1, 1));
        let run = drive_with(Control::Listen, "model", 1, world(wake_word().chain(command())), &[]);
        assert_eq!(run.starts(), [true], "a command without room is dropped");
        assert_eq!(run.count("report"), 1);
    }

    #[test]
    fn a_lost_microphone_is_reported_once_and_opened_again() {
        let mut world = world([Act::Fail].into_iter().chain(wake_word()).chain(command()));
        world.open_errors = 3;
        let run = drive_with(Control::Listen, "model", 8, world, &[]);
        assert_eq!((run.count("report"), run.count("open")), (1, 2));
        assert_eq!(run.starts(), [true, false]);
    }

    #[test]
    fn a_push_without_a_microphone_is_given_up() {
        let mut world = world(command());
        world.open_errors = 1;
        let run = drive_with(Control::Push, "", 8, world, &[Control::Stop]);
        assert_eq!(run.starts(), [true]);
        assert_eq!((run.count("report"), run.count("open")), (1, 0));
    }

    #[test]
    fn a_microphone_without_audio_is_given_up() {
        let run = run_script(Control::Listen, (0..STALLED_READS).map(|_| Act::Audio(vec![])));
        assert_eq!((run.count(&format!("report {}", CaptureError::Lost.message())), run.count("open")), (1, 2));
    }

    #[test]
    fn a_bad_model_leaves_push_to_talk() {
        let mut world = world(command());
        world.load_error = true;
        let run = drive_with(Control::Listen, "model", 8, world, &[Control::Push, Control::Stop]);
        assert_eq!(run.starts(), [true, false]);
        let report = format!("report {}", CaptureError::WakeModel.message());
        assert_eq!(run.world.log, ["load", report.as_str(), "open", "close"]);
    }

    #[test]
    fn the_chime_is_short_and_quiet_and_does_not_click() {
        let samples = chime_samples();
        assert_eq!(samples.len(), 2880);
        assert_eq!(samples[0], 0);
        assert!(samples.last().unwrap().abs() < 100);
        let peak = samples.iter().map(|sample| sample.unsigned_abs()).max().unwrap();
        assert!((3000..=5000).contains(&peak));
    }
}
