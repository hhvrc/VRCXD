//! Where a spoken command starts and ends, from the loudness of the audio alone.

use std::time::Duration;

const FRAME_MS: usize = 20;
pub(super) const FRAME: usize = super::SAMPLE_RATE as usize * FRAME_MS / 1000;
/// The most of a command that is sent: 8 seconds.
const MAX_SAMPLES: usize = 8 * super::SAMPLE_RATE as usize;
/// How long somebody may take to start speaking: 4 seconds.
const START_FRAMES: usize = 4000 / FRAME_MS;
/// Loud frames in a row that count as the start of speech rather than a click.
const ONSET_FRAMES: usize = 3;
/// What is kept from before the start, whose first sounds are often too quiet to be noticed.
const LEAD_SAMPLES: usize = 15 * FRAME;
/// The silence kept after the last word.
const TAIL_FRAMES: usize = 10;
/// Less speech than this is a cough or a knock.
const SHORTEST_FRAMES: usize = 8;

/// How loud the room is when nobody speaks. It falls quickly and rises slowly, so speech hardly
/// moves it while a fan that was switched on stops counting as speech within a few seconds.
#[derive(Clone, Copy, Debug)]
pub(super) struct NoiseFloor(f32);

impl Default for NoiseFloor {
    fn default() -> Self {
        Self(60.0)
    }
}

impl NoiseFloor {
    pub(super) fn observe(&mut self, audio: &[i16]) {
        for frame in audio.as_chunks::<FRAME>().0 {
            self.is_speech(frame);
        }
    }

    /// A floor that was measured before, held to the range it moves in. It is where listening
    /// starts; the room still moves it afterwards.
    pub(super) fn new(level: f32) -> Self {
        if level.is_finite() { Self(level.clamp(10.0, 1000.0)) } else { Self::default() }
    }

    pub(super) fn level(self) -> f32 {
        self.0
    }

    /// The loudness above which a frame is speech.
    pub(super) fn speech_above(self) -> f32 {
        (self.0 * 3.0).max(150.0)
    }

    fn is_speech(&mut self, frame: &[i16]) -> bool {
        let loudness = loudness(frame);
        let speech = loudness > self.speech_above();
        let floor = if loudness < self.0 { self.0 * 0.8 + loudness * 0.2 } else { (self.0 * 1.005).min(loudness) };
        self.0 = floor.clamp(10.0, 1000.0);
        speech
    }
}

/// How loud a frame is: the root mean square of its samples around their mean.
pub(super) fn loudness(frame: &[i16]) -> f32 {
    let count = frame.len() as f32;
    // A constant offset, which cheap microphones have, is not sound.
    let mean = frame.iter().map(|&sample| f32::from(sample)).sum::<f32>() / count;
    (frame.iter().map(|&sample| (f32::from(sample) - mean).powi(2)).sum::<f32>() / count).sqrt()
}

#[derive(Debug, PartialEq)]
pub(super) enum Step {
    Recording,
    /// Nobody spoke.
    Nothing,
    Command(Vec<i16>),
}

/// Collects one command. Once `push` has returned something other than `Recording` it is done.
pub(super) struct Segmenter {
    noise: NoiseFloor,
    silence_frames: usize,
    ignored_frames: usize,
    /// Samples that do not fill a frame yet.
    pending: Vec<i16>,
    /// The command, or the lead before it.
    audio: Vec<i16>,
    age: usize,
    start_limit: usize,
    started: bool,
    loud_run: usize,
    loud: usize,
    quiet_run: usize,
}

impl Segmenter {
    /// `ignored` is how long nothing counts as the start of speech; it is still kept as the lead,
    /// for somebody who speaks right on.
    pub(super) fn new(noise: NoiseFloor, silence_ms: u32, ignored: Duration) -> Self {
        Self {
            noise,
            silence_frames: silence_ms.clamp(300, 3000) as usize / FRAME_MS,
            ignored_frames: ignored.as_millis() as usize / FRAME_MS,
            pending: Vec::new(),
            audio: Vec::new(),
            age: 0,
            start_limit: START_FRAMES,
            started: false,
            loud_run: 0,
            loud: 0,
            quiet_run: 0,
        }
    }

    pub(super) fn continuation(noise: NoiseFloor, silence: u32, ignored: Duration) -> Self {
        let mut segment = Self::new(noise, silence, ignored);
        segment.start_limit = 5000 / FRAME_MS + segment.ignored_frames;
        segment
    }

    pub(super) fn noise(&self) -> NoiseFloor {
        self.noise
    }

    pub(super) fn push(&mut self, audio: &[i16]) -> Step {
        let mut pending = std::mem::take(&mut self.pending);
        pending.extend_from_slice(audio);
        let (frames, rest) = pending.as_chunks::<FRAME>();
        for frame in frames {
            let step = self.frame(frame);
            if step != Step::Recording {
                return step;
            }
        }
        self.pending = rest.to_vec();
        Step::Recording
    }

    fn frame(&mut self, frame: &[i16]) -> Step {
        let speech = self.noise.is_speech(frame);
        self.age += 1;
        self.audio.extend_from_slice(frame);
        if !self.started {
            self.loud_run = if speech && self.age > self.ignored_frames { self.loud_run + 1 } else { 0 };
            if self.loud_run < ONSET_FRAMES {
                return self.wait();
            }
            self.started = true;
            self.loud = self.loud_run;
            self.quiet_run = 0;
            return Step::Recording;
        }

        if speech {
            self.loud += 1;
            self.quiet_run = 0;
        } else {
            self.quiet_run += 1;
        }
        let ended = self.quiet_run >= self.silence_frames;
        if ended && self.loud < SHORTEST_FRAMES {
            self.started = false;
            self.loud_run = 0;
            return self.wait();
        }
        if !ended && self.audio.len() < MAX_SAMPLES {
            return Step::Recording;
        }
        let mut command = std::mem::take(&mut self.audio);
        command.truncate(command.len() - self.quiet_run.saturating_sub(TAIL_FRAMES) * FRAME);
        command.truncate(MAX_SAMPLES);
        Step::Command(command)
    }

    fn wait(&mut self) -> Step {
        self.audio.drain(..self.audio.len().saturating_sub(LEAD_SAMPLES));
        if self.age >= self.start_limit { Step::Nothing } else { Step::Recording }
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn continuation_closes_after_five_seconds_plus_the_cue() {
        let segment = Segmenter::continuation(NoiseFloor::default(), 700, Duration::from_millis(200));
        assert_eq!(segment.start_limit, 260);
        assert_eq!(segment.ignored_frames, 10);
    }
    use super::*;

    fn tone(ms: usize, level: i16) -> Vec<i16> {
        (0..ms * 16).map(|i| if i % 20 < 10 { level } else { -level }).collect()
    }

    fn segmenter() -> Segmenter {
        Segmenter::new(NoiseFloor::default(), 800, Duration::ZERO)
    }

    /// Feeds the audio in chunks that fit no frame, as a sound device does.
    fn feed(segmenter: &mut Segmenter, audio: &[i16]) -> Step {
        for chunk in audio.chunks(777) {
            let step = segmenter.push(chunk);
            if step != Step::Recording {
                return step;
            }
        }
        Step::Recording
    }

    #[test]
    fn a_command_ends_after_silence_and_keeps_a_little_around_it() {
        let audio = [tone(1000, 5), tone(1000, 3000), tone(400, 5), tone(600, 3000), tone(1000, 5)].concat();
        let Step::Command(command) = feed(&mut segmenter(), &audio) else { panic!("no command") };
        // The pause is shorter than the limit and stays inside: 2000 ms, 200 ms after it and up to
        // 300 ms before it.
        let ms = command.len() / 16;
        assert!((2380..=2520).contains(&ms), "{ms} ms");
    }

    #[test]
    fn a_command_is_cut_at_eight_seconds() {
        let Step::Command(command) = feed(&mut segmenter(), &tone(9000, 3000)) else { panic!("no command") };
        assert_eq!(command.len() * 2, 256_000);
    }

    #[test]
    fn nobody_speaking_ends_without_a_command() {
        let mut quiet = segmenter();
        assert_eq!(feed(&mut quiet, &tone(3900, 20)), Step::Recording);
        assert_eq!(feed(&mut quiet, &tone(200, 20)), Step::Nothing);
    }

    #[test]
    fn knocks_are_not_a_command() {
        let knock = [tone(100, 6000), tone(1000, 5)].concat();
        assert_eq!(feed(&mut segmenter(), &knock.repeat(5)), Step::Nothing);
    }

    #[test]
    fn the_chime_does_not_start_a_command() {
        let mut after_wake = Segmenter::new(NoiseFloor::default(), 800, Duration::from_millis(280));
        let audio = [tone(280, 3000), tone(3900, 5)].concat();
        assert_eq!(feed(&mut after_wake, &audio), Step::Nothing);
    }

    #[test]
    fn steady_noise_stops_counting_as_speech() {
        let mut noise = NoiseFloor::default();
        let hum = tone(8000, 500);
        assert!(noise.is_speech(&hum[..FRAME]));
        noise.observe(&hum);
        assert!(!noise.is_speech(&hum[..FRAME]));
        assert!(noise.is_speech(&tone(20, 5000)));
    }

    #[test]
    fn a_constant_offset_is_silence() {
        assert!(!NoiseFloor::default().is_speech(&[2000; FRAME]));
    }

    #[test]
    fn a_measured_floor_is_held_to_its_range() {
        let levels = [0.0, 40.0, 5000.0, f32::NAN, f32::INFINITY].map(|level| NoiseFloor::new(level).level());
        assert_eq!(levels, [10.0, 40.0, 1000.0, 60.0, 60.0]);
        assert_eq!(NoiseFloor::new(40.0).speech_above(), 150.0);
        assert_eq!(NoiseFloor::new(200.0).speech_above(), 600.0);
    }

    #[test]
    fn the_silence_limit_is_held_to_its_range() {
        assert_eq!(Segmenter::new(NoiseFloor::default(), 0, Duration::ZERO).silence_frames, 15);
        assert_eq!(Segmenter::new(NoiseFloor::default(), u32::MAX, Duration::ZERO).silence_frames, 150);
    }
}
