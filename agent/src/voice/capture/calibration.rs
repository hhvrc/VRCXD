//! What a microphone and a voice need, worked out from samples somebody was asked to record: the
//! room with nobody speaking, and then the wake phrase, or a command, three times over. Nothing is
//! recorded, asked or kept here; the samples are judged and dropped.

use super::segment::{FRAME, NoiseFloor, loudness};
use super::{CaptureConfig, CaptureError, SAMPLE_RATE, WakeWord};

const FRAME_MS: usize = FRAME * 1000 / SAMPLE_RATE as usize;
/// A sample shorter than this was cut off, and one longer was not recorded for this.
const SHORTEST: usize = 2 * SAMPLE_RATE as usize;
const LONGEST: usize = 30 * SAMPLE_RATE as usize;
const SPEECH_SAMPLES: usize = 3;
/// The loudest room that leaves a voice enough room above it: speech has to be three times as loud.
const LOUDEST_ROOM: f32 = 600.0;
/// The least speech in a sample, 300 ms. Less is a cough, or somebody too far away.
const SPEECH_FRAMES: usize = 15;
/// A sample at the edge of what 16 bits hold.
const CLIPPED: u16 = 32_700;
/// The silence that ends a command, whatever the pauses in the samples were.
const SILENCE_MS: std::ops::RangeInclusive<usize> = 600..=2000;
/// What the model is given at a time, as a read of the microphone gives it: 50 ms.
const WAKE_STEP: usize = 800;
/// The least a model has to score for a wake phrase that was spoken on request.
const HEARD: f32 = 0.4;
/// A model that scores a quiet room like this hears its word in anything.
const FALSE_ALARM: f32 = 0.5;
/// How far the spoken phrase has to score above the quiet room for a threshold to fit between.
const MARGIN: f32 = 0.2;
/// A quiet room is the least a model will mistake for its word, so however low it scores, the
/// threshold does not follow it below this.
const LOWEST_THRESHOLD: f32 = 0.3;

const LENGTH: &str = "Calibration needs about 3 seconds of quiet and three samples of about 4 seconds.";
const NOISY: &str = "The room is too loud for voice control. Try a quieter place or another microphone.";
const NOT_QUIET: &str = "There was sound in the quiet sample. Stay silent while it is recorded.";
const NO_SPEECH: &str = "A sample had too little speech in it. Speak up, or move closer to the microphone.";
const TOO_LOUD: &str = "A sample was too loud for the microphone. Lower its level, or move back from it.";
const NOT_HEARD: &str =
    "The wake word was not heard clearly in every sample. Say it once in each, as you normally would.";
const ALWAYS_HEARD: &str =
    "The wake word model hears its word in background noise or ordinary speech, so it cannot be calibrated.";

/// `load` is called only when a wake word model is configured.
pub(super) fn calibrate<W: WakeWord>(
    config: &CaptureConfig,
    quiet: &[i16],
    speech: &[Vec<i16>],
    ordinary: &[Vec<i16>],
    load: impl FnOnce() -> Result<W, CaptureError>,
) -> Result<CaptureConfig, &'static str> {
    let usable = |sample: &[i16]| (SHORTEST..=LONGEST).contains(&sample.len());
    if speech.len() != SPEECH_SAMPLES || !usable(quiet) || !speech.iter().all(|sample| usable(sample)) {
        return Err(LENGTH);
    }
    let floor = room(quiet)?;
    let mut pause = 0;
    for sample in speech {
        pause = pause.max(longest_pause(floor, sample)?);
    }
    let mut calibrated = config.clone();
    calibrated.noise_floor = floor.level();
    // A pause between two words must not end the command, so the silence that does is clearly
    // longer than the longest one that was heard.
    let silence = (pause * FRAME_MS * 2 + 200).clamp(*SILENCE_MS.start(), *SILENCE_MS.end());
    calibrated.silence_ms = silence as u32;
    if !config.wake_model.is_empty() {
        let mut model = load().map_err(CaptureError::message)?;
        calibrated.threshold = threshold(&mut model, quiet, speech, ordinary).map_err(|error| match error {
            Poor::Model(error) => error.message(),
            Poor::Samples(message) => message,
        })?;
    }
    Ok(calibrated)
}

fn levels(audio: &[i16]) -> Vec<f32> {
    audio.as_chunks::<FRAME>().0.iter().map(|frame| loudness(frame)).collect()
}

/// The noise floor of the room: the loudness of the middle frame, which a click or two does not move.
fn room(quiet: &[i16]) -> Result<NoiseFloor, &'static str> {
    let levels = levels(quiet);
    let mut sorted = levels.clone();
    sorted.sort_by(f32::total_cmp);
    let median = sorted[sorted.len() / 2];
    if median > LOUDEST_ROOM {
        return Err(NOISY);
    }
    let floor = NoiseFloor::new(median);
    // More than a tenth of it would be speech to the floor it gives: somebody talked, or the noise
    // comes and goes, and the middle of it says little about the room.
    let loud = levels.iter().filter(|&&level| level > floor.speech_above()).count();
    if loud * 10 > levels.len() {
        return Err(NOT_QUIET);
    }
    Ok(floor)
}

/// The longest pause inside what was said, in frames.
fn longest_pause(floor: NoiseFloor, sample: &[i16]) -> Result<usize, &'static str> {
    let clipped = sample.iter().filter(|sample| sample.unsigned_abs() >= CLIPPED).count();
    if clipped * 200 > sample.len() {
        return Err(TOO_LOUD);
    }
    let speech: Vec<bool> = levels(sample).iter().map(|&level| level > floor.speech_above()).collect();
    if speech.iter().filter(|&&speech| speech).count() < SPEECH_FRAMES {
        return Err(NO_SPEECH);
    }
    let first = speech.iter().position(|&speech| speech).unwrap_or(0);
    let last = speech.iter().rposition(|&speech| speech).unwrap_or(0);
    let pauses = speech[first..=last].split(|&speech| speech);
    Ok(pauses.map(<[bool]>::len).max().unwrap_or(0))
}

enum Poor {
    Model(CaptureError),
    Samples(&'static str),
}

/// Compare wake samples with both quiet and ordinary commands recorded without the wake word. The limits above keep it below the first and under 0.75.
fn threshold<W: WakeWord>(
    model: &mut W,
    quiet: &[i16],
    speech: &[Vec<i16>],
    ordinary: &[Vec<i16>],
) -> Result<f32, Poor> {
    let mut negative = peak(model, quiet).map_err(Poor::Model)?;
    for clip in ordinary {
        negative = negative.max(peak(model, clip).map_err(Poor::Model)?);
    }
    if negative >= FALSE_ALARM {
        return Err(Poor::Samples(ALWAYS_HEARD));
    }
    let mut positive = f32::INFINITY;
    for sample in speech {
        positive = positive.min(peak(model, sample).map_err(Poor::Model)?);
    }
    if positive < HEARD || positive - negative < MARGIN {
        return Err(Poor::Samples(NOT_HEARD));
    }
    let middle = ((positive + negative) / 2.0).max(LOWEST_THRESHOLD);
    Ok((middle * 100.0).round() / 100.0)
}

/// The highest score the model gives while it hears the sample, from nothing before it.
fn peak<W: WakeWord>(model: &mut W, audio: &[i16]) -> Result<f32, CaptureError> {
    model.reset()?;
    let mut peak = 0.0f32;
    for step in audio.chunks(WAKE_STEP) {
        peak = peak.max(model.score(step)?);
    }
    Ok(peak)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Scores a step by its loudest sample, 10000 being certain, and never below `idle`.
    struct FakeWake {
        idle: f32,
        broken: bool,
        resets: usize,
    }

    impl WakeWord for FakeWake {
        fn heard(&mut self, _: &[i16]) -> Result<bool, CaptureError> {
            unreachable!("calibration asks for scores")
        }

        fn score(&mut self, audio: &[i16]) -> Result<f32, CaptureError> {
            if self.broken {
                return Err(CaptureError::WakeModel);
            }
            let loudest = audio.iter().map(|sample| sample.unsigned_abs()).max().unwrap_or(0);
            Ok((f32::from(loudest) / 10_000.0).min(1.0).max(self.idle))
        }

        fn reset(&mut self) -> Result<(), CaptureError> {
            self.resets += 1;
            Ok(())
        }
    }

    fn tone(ms: usize, level: i16) -> Vec<i16> {
        (0..ms * 16).map(|i| if i % 20 < 10 { level } else { -level }).collect()
    }

    /// Four seconds in a room at 40: two words at `level` with `pause_ms` between them.
    fn spoken(level: i16, pause_ms: usize) -> Vec<i16> {
        let rest = 4000 - 500 - 600 - pause_ms - 700;
        [tone(500, 40), tone(600, level), tone(pause_ms, 40), tone(700, level), tone(rest, 40)].concat()
    }

    fn quiet() -> Vec<i16> {
        tone(3000, 40)
    }

    fn config(model: &str) -> CaptureConfig {
        CaptureConfig { microphone: "mic".into(), wake_model: model.into(), chime: false, ..Default::default() }
    }

    fn without_model(quiet: &[i16], speech: &[Vec<i16>]) -> Result<CaptureConfig, &'static str> {
        calibrate(&config(""), quiet, speech, &[], || -> Result<FakeWake, _> { panic!("no model is configured") })
    }

    fn with_model(idle: f32, speech: &[Vec<i16>]) -> Result<CaptureConfig, &'static str> {
        calibrate(&config("model"), &quiet(), speech, &[], || Ok(FakeWake { idle, broken: false, resets: 0 }))
    }

    #[test]
    fn the_room_and_the_pauses_set_the_floor_and_the_silence() {
        let speech = [spoken(3000, 100), spoken(4000, 300), spoken(2500, 200)];
        let calibrated = without_model(&quiet(), &speech).unwrap();
        assert_eq!(calibrated.noise_floor, 40.0);
        // Twice the longest pause and 200 ms.
        assert_eq!(calibrated.silence_ms, 800);
        // What was not measured stays as it was.
        assert_eq!((calibrated.threshold, calibrated.chime, calibrated.microphone.as_str()), (0.5, false, "mic"));
    }

    #[test]
    fn the_silence_is_held_to_its_range() {
        let brisk = without_model(&quiet(), &[spoken(3000, 0), spoken(3000, 20), spoken(3000, 40)]).unwrap();
        assert_eq!(brisk.silence_ms, 600);
        let slow = without_model(&quiet(), &[spoken(3000, 1500), spoken(3000, 100), spoken(3000, 100)]).unwrap();
        assert_eq!(slow.silence_ms, 2000);
    }

    #[test]
    fn a_loud_room_raises_the_floor_and_a_click_does_not() {
        let room = [tone(1400, 300), tone(60, 9000), tone(1540, 300)].concat();
        let speech = [spoken(5000, 100), spoken(5000, 100), spoken(5000, 100)];
        assert_eq!(without_model(&room, &speech).unwrap().noise_floor, 300.0);
        // A constant offset is not noise, and a muted room still gives a floor that is in range.
        let offset: Vec<i16> = quiet().iter().map(|sample| sample + 2000).collect();
        assert_eq!(without_model(&offset, &speech).unwrap().noise_floor, 40.0);
        assert_eq!(without_model(&vec![0; 48_000], &speech).unwrap().noise_floor, 10.0);
    }

    #[test]
    fn samples_of_the_wrong_number_or_length_are_refused() {
        let speech = [spoken(3000, 100), spoken(3000, 100), spoken(3000, 100)];
        assert_eq!(without_model(&quiet(), &speech[..2]).err(), Some(LENGTH));
        assert_eq!(without_model(&quiet(), &[speech.to_vec(), speech.to_vec()].concat()).err(), Some(LENGTH));
        assert_eq!(without_model(&quiet()[..16_000], &speech).err(), Some(LENGTH));
        assert_eq!(without_model(&[], &speech).err(), Some(LENGTH));
        assert_eq!(without_model(&vec![0; LONGEST + 1], &speech).err(), Some(LENGTH));
        let cut = [speech[0].clone(), speech[0][..20_000].to_vec(), speech[0].clone()];
        assert_eq!(without_model(&quiet(), &cut).err(), Some(LENGTH));
    }

    #[test]
    fn a_room_that_is_loud_or_not_quiet_is_refused() {
        let speech = [spoken(9000, 100), spoken(9000, 100), spoken(9000, 100)];
        assert_eq!(without_model(&tone(3000, 700), &speech).err(), Some(NOISY));
        let talked = [tone(1500, 40), tone(600, 3000), tone(900, 40)].concat();
        assert_eq!(without_model(&talked, &speech).err(), Some(NOT_QUIET));
    }

    #[test]
    fn samples_without_speech_or_too_loud_are_refused() {
        let good = spoken(3000, 100);
        // Nothing, a knock, and a voice that does not rise above the room.
        for poor in [tone(4000, 40), [tone(1000, 40), tone(100, 6000), tone(2900, 40)].concat(), spoken(140, 100)] {
            let speech = [good.clone(), poor, good.clone()];
            assert_eq!(without_model(&quiet(), &speech).err(), Some(NO_SPEECH));
        }
        let speech = [good.clone(), good.clone(), spoken(i16::MAX, 100)];
        assert_eq!(without_model(&quiet(), &speech).err(), Some(TOO_LOUD));
        // A voice has to be three times as loud as its own room, not as an empty one.
        let soft = [spoken(1200, 100), spoken(1200, 100), spoken(1200, 100)];
        assert!(without_model(&quiet(), &soft).is_ok());
        assert_eq!(without_model(&tone(3000, 500), &soft).err(), Some(NO_SPEECH));
    }

    #[test]
    fn ordinary_commands_are_negative_wake_examples() {
        let speech = [spoken(9000, 100), spoken(9000, 100), spoken(9000, 100)];
        let mut model = FakeWake { idle: 0.0, broken: false, resets: 0 };
        assert_eq!(threshold(&mut model, &quiet(), &speech, &[spoken(3000, 100)]).ok(), Some(0.6));
        assert!(matches!(
            threshold(&mut model, &quiet(), &speech, &[spoken(9000, 100)]),
            Err(Poor::Samples(ALWAYS_HEARD))
        ));
    }

    #[test]
    fn the_threshold_lies_between_the_phrase_and_the_room() {
        // The phrase scores 0.9, 0.7 and 0.8, and the room 0.1.
        let speech = [spoken(9000, 100), spoken(7000, 100), spoken(8000, 100)];
        let calibrated = with_model(0.1, &speech).unwrap();
        assert_eq!(calibrated.threshold, 0.4);
        assert_eq!((calibrated.noise_floor, calibrated.silence_ms), (40.0, 600));
    }

    #[test]
    fn the_threshold_does_not_follow_a_silent_room_down() {
        let weak = [spoken(4500, 100), spoken(9000, 100), spoken(9000, 100)];
        assert_eq!(with_model(0.0, &weak).unwrap().threshold, 0.3);
        let certain = [spoken(10_000, 100), spoken(10_000, 100), spoken(10_000, 100)];
        assert_eq!(with_model(0.44, &certain).unwrap().threshold, 0.72);
        assert_eq!(with_model(0.0, &certain).unwrap().threshold, 0.5);
    }

    #[test]
    fn a_phrase_the_model_does_not_tell_from_the_room_is_refused() {
        // One sample in which the phrase was not said scores too low.
        let missed = [spoken(9000, 100), spoken(3000, 100), spoken(9000, 100)];
        assert_eq!(with_model(0.0, &missed).err(), Some(NOT_HEARD));
        // Heard, but the room scores nearly as much.
        let close = [spoken(5500, 100), spoken(5500, 100), spoken(5500, 100)];
        assert_eq!(with_model(0.4, &close).err(), Some(NOT_HEARD));
        let good = [spoken(9000, 100), spoken(9000, 100), spoken(9000, 100)];
        assert_eq!(with_model(0.6, &good).err(), Some(ALWAYS_HEARD));
    }

    #[test]
    fn a_model_that_cannot_be_used_is_an_error_and_each_sample_starts_it_afresh() {
        let speech = [spoken(9000, 100), spoken(9000, 100), spoken(9000, 100)];
        let message = CaptureError::WakeModel.message();
        let missing =
            calibrate(&config("model"), &quiet(), &speech, &[], || Err::<FakeWake, _>(CaptureError::WakeModel));
        assert_eq!(missing.err(), Some(message));
        let broken = || Ok(FakeWake { idle: 0.0, broken: true, resets: 0 });
        assert_eq!(calibrate(&config("model"), &quiet(), &speech, &[], broken).err(), Some(message));

        let mut model = FakeWake { idle: 0.0, broken: false, resets: 0 };
        assert_eq!(threshold(&mut model, &quiet(), &speech, &[]).ok(), Some(0.45));
        assert_eq!(model.resets, 4);
    }

    #[test]
    fn poor_samples_are_refused_before_the_model_is_loaded() {
        let speech = [spoken(9000, 100), tone(4000, 40), spoken(9000, 100)];
        let refused = calibrate(&config("model"), &quiet(), &speech, &[], || -> Result<FakeWake, _> {
            panic!("the model was loaded for samples that are refused")
        });
        assert_eq!(refused.err(), Some(NO_SPEECH));
    }
}
