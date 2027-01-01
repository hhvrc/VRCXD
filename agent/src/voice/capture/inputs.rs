//! Keep one detector and one command stream even when both microphones hear the speaker.
use super::*;
use std::sync::atomic::{AtomicBool, Ordering};

static HEADSET: AtomicBool = AtomicBool::new(false);
pub(in crate::voice) fn headset(game: &crate::game::GameStatus) {
    HEADSET.store(game.steamvr_running && !game.hmd_afk, Ordering::Relaxed);
}

#[derive(Clone, Copy, Debug, Default, PartialEq, serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(in crate::voice) enum Mode {
    #[default]
    Manual,
    Both,
    Automatic,
}

struct Source {
    name: String,
    mic: Option<device::Mic>,
    noise: NoiseFloor,
    retry: Instant,
    level: f32,
    empty: u32,
}

impl Source {
    fn new(name: &str, floor: f32) -> Self {
        Self { name: name.into(), mic: None, noise: NoiseFloor::new(floor), retry: Instant::now(), level: 0., empty: 0 }
    }
    fn connect(&mut self) -> Result<(), CaptureError> {
        if self.mic.is_none() && Instant::now() >= self.retry {
            self.retry = Instant::now() + Duration::from_secs(5);
            self.mic = Some(device::Mic::open(&self.name)?);
            self.empty = 0;
            self.level = 0.;
        }
        Ok(())
    }
    fn frame(&mut self, wait: bool) -> Vec<i16> {
        let Some(m) = &mut self.mic else { return vec![] };
        #[cfg(windows)]
        let result = if wait { m.read() } else { m.drain() };
        #[cfg(not(windows))]
        let result = {
            let _ = wait;
            m.read()
        };
        if let Ok(samples) = result {
            if !samples.is_empty() {
                self.empty = 0;
                self.level = signal(self.level, &mut self.noise, &samples);
                return samples;
            }
            self.empty += 1;
            if self.empty < STALLED_READS {
                return vec![];
            }
        }
        self.mic = None;
        self.level = 0.;
        vec![]
    }
}

fn signal(previous: f32, noise: &mut NoiseFloor, samples: &[i16]) -> f32 {
    let snr = segment::loudness(samples) / noise.speech_above();
    noise.observe(samples);
    snr.max(previous * 0.72)
}

fn select(second: bool, a: f32, b: f32) -> bool {
    // Keep a small lead through pauses and echoes instead of switching mid-syllable.
    if second { a <= 1.4 * b.max(0.5) } else { b > 1.4 * a.max(0.5) }
}

pub(super) struct Inputs {
    sources: [Source; 2],
    mode: Mode,
    second: bool,
    active: [bool; 2],
}

impl Inputs {
    pub(super) fn open(name: &str, c: &CaptureConfig) -> Result<Self, CaptureError> {
        let mode =
            if c.second_microphone.is_empty() || c.second_microphone == name { Mode::Manual } else { c.input_mode };
        let mut inputs = Self {
            sources: [Source::new(name, c.noise_floor), Source::new(&c.second_microphone, c.secondary_noise_floor)],
            mode,
            second: false,
            active: [false; 2],
        };
        inputs.connect()?;
        Ok(inputs)
    }
    fn connect(&mut self) -> Result<(), CaptureError> {
        let preferred = usize::from(self.mode == Mode::Automatic && HEADSET.load(Ordering::Relaxed));
        let other = 1 - preferred;
        let first = self.sources[preferred].connect();
        if self.mode == Mode::Both || (self.mode == Mode::Automatic && self.sources[preferred].mic.is_none()) {
            let _ = self.sources[other].connect();
        } else {
            self.sources[other].mic = None;
            self.sources[other].retry = Instant::now();
        }
        let active = self.sources.each_ref().map(|s| s.mic.is_some());
        if active != self.active {
            tracing::info!(primary = active[0], secondary = active[1], "Voice microphones active");
            self.active = active;
        }
        if active == [false, false] {
            first?;
            return Err(CaptureError::Lost);
        }
        Ok(())
    }
}
impl Microphone for Inputs {
    fn read(&mut self) -> Result<Vec<i16>, CaptureError> {
        self.connect()?;
        let [a, b] = &mut self.sources;
        let wait = a.mic.is_none();
        let x = a.frame(true);
        let y = b.frame(wait);
        self.second = if x.is_empty() {
            true
        } else if y.is_empty() {
            false
        } else {
            select(self.second, a.level, b.level)
        };
        Ok(if self.second { y } else { x })
    }
}

#[test]
fn louder_speech_wins_over_room_noise_without_flapping() {
    let mut loud_room = NoiseFloor::new(500.);
    let mut quiet_room = NoiseFloor::new(20.);
    let a = signal(0., &mut loud_room, &[-500, 500].repeat(160));
    let b = signal(0., &mut quiet_room, &[-400, 400].repeat(160));
    assert!(select(false, a, b));
    assert!(select(true, 1.1, 1.));
    assert!(!select(true, b, a));
    assert_eq!(CaptureConfig::default().input_mode, Mode::Manual);
}
