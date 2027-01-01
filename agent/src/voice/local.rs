//! Commands this PC can recognize by itself: after the wake word, the clip is matched against the
//! phrases the caller offers, with the speech engine Windows already has. It answers with one of
//! those phrases or with nothing, and nothing means the voice worker should listen instead.
//! Neither the audio, the phrases nor the result is logged or written anywhere.
//!
//! Vosk is not used: it would need a library and a model that the PC does not have.

#[cfg(windows)]
mod sapi;

#[cfg(any(windows, test))]
use std::collections::HashMap;

/// How long a turn may wait here before the voice worker gets it.
#[cfg(windows)]
const BUDGET: std::time::Duration = std::time::Duration::from_millis(1500);
/// A fifth of a second to eight seconds of 16 kHz mono s16le, the longest command `capture` hands on.
#[cfg(any(windows, test))]
const CLIP_BYTES: std::ops::RangeInclusive<usize> = 6_400..=256_000;
#[cfg(any(windows, test))]
const MAX_PHRASES: usize = 512;
/// The engine's own confidences, 0 to 1. A wrong guess acts on the game, a missed one only costs
/// the trip to the voice worker, so these are strict.
#[cfg(any(windows, test))]
const PHRASE_CONFIDENCE: f32 = 0.8;
#[cfg(any(windows, test))]
const WORD_CONFIDENCE: f32 = 0.6;
/// How far the best phrase has to be ahead of the next one.
#[cfg(any(windows, test))]
const LEAD: f32 = 0.1;

/// Starts the recognizer, so that the first command does not wait for it. Returns at once.
pub(super) fn warm() {
    #[cfg(windows)]
    sapi::worker();
}

/// The one of `phrases`, as it was given, that `pcm` (16 kHz mono s16le) says from start to end.
/// `None` when it says something else, when it is unclear which one it says, and when the PC
/// cannot tell in time.
pub(super) async fn recognize(pcm: &[u8], phrases: &[String]) -> Option<String> {
    #[cfg(windows)]
    {
        if !usable(pcm) {
            return None;
        }
        let vocabulary = Vocabulary::new(phrases)?;
        let (reply, answer) = tokio::sync::oneshot::channel();
        let job = sapi::Job { pcm: pcm.to_vec(), vocabulary, deadline: std::time::Instant::now() + BUDGET, reply };
        // A recognizer that is still busy is not worth queueing behind.
        sapi::worker()?.try_send(job).ok()?;
        tokio::time::timeout(BUDGET, answer).await.ok()?.ok()?
    }
    #[cfg(not(windows))]
    {
        let _ = (pcm, phrases);
        None
    }
}

#[cfg(any(windows, test))]
fn usable(pcm: &[u8]) -> bool {
    CLIP_BYTES.contains(&pcm.len()) && pcm.len().is_multiple_of(2)
}

/// What the engine listens for, and what each entry means to the caller.
#[cfg(any(windows, test))]
#[derive(Debug, PartialEq)]
struct Vocabulary {
    words: Vec<String>,
    /// Beside `words`. `None` marks words that are listened for but cannot be answered with, since
    /// leaving them out would let the engine pick the nearest other phrase.
    answers: Vec<Option<String>>,
}

#[cfg(any(windows, test))]
impl Vocabulary {
    fn new(phrases: &[String]) -> Option<Self> {
        if phrases.len() > MAX_PHRASES {
            return None;
        }
        let (mut words, mut answers) = (Vec::new(), Vec::<Option<String>>::new());
        let (mut seen, mut unsupported) = (HashMap::<String, usize>::new(), Vec::<String>::new());
        for phrase in phrases {
            let spoken = spoken(phrase);
            if !supported(&spoken) {
                unsupported.push(spoken);
            } else if let Some(&at) = seen.get(&spoken) {
                // Two different phrases that are said the same way.
                if answers[at].as_ref() != Some(phrase) {
                    answers[at] = None;
                }
            } else {
                seen.insert(spoken.clone(), words.len());
                words.push(spoken);
                answers.push(Some(phrase.clone()));
            }
        }
        // "Turn shirt on" must not answer for a "turn shirt 2 on" the engine was never told about.
        for (said, answer) in words.iter().zip(&mut answers) {
            if unsupported.iter().any(|long| within(said, long)) {
                *answer = None;
            }
        }
        answers.iter().any(Option::is_some).then_some(Self { words, answers })
    }
}

#[cfg(any(windows, test))]
fn spoken(phrase: &str) -> String {
    let phrase = phrase.trim().trim_end_matches(['.', '?', '!']).to_ascii_lowercase();
    phrase.split([' ', '-', '_', ',']).filter(|word| !word.is_empty()).collect::<Vec<_>>().join(" ")
}

/// Plain English words only: the engine gives digits, symbols and other scripts readings of its own.
#[cfg(any(windows, test))]
fn supported(spoken: &str) -> bool {
    spoken.len() <= 96
        && !spoken.is_empty()
        && spoken.split(' ').all(|word| {
            word.starts_with(|c: char| c.is_ascii_lowercase())
                && word.bytes().all(|b| b.is_ascii_lowercase() || b == b'\'')
        })
}

/// Whether `long` is `said` with something more in it, at any place.
#[cfg(any(windows, test))]
fn within(said: &str, long: &str) -> bool {
    // What the engine is not given may be stuck to a word, as in "shirt2".
    let mut long = long.split(|c: char| !c.is_ascii_lowercase() && c != '\'').filter(|word| !word.is_empty());
    said.split(' ').all(|word| long.any(|other| other == word))
}

/// One stretch of speech in the clip.
#[cfg(any(windows, test))]
#[derive(Clone, Copy, Debug)]
struct Heard {
    /// Index into the vocabulary, or `None` for speech that is not one of its phrases.
    phrase: Option<usize>,
    confidence: f32,
    weakest_word: f32,
    /// The confidence of the best other phrase, when the engine considered one.
    rival: Option<f32>,
}

/// Only a clip that is one clear phrase and nothing else is answered here.
#[cfg(any(windows, test))]
fn decide(heard: &[Heard], answers: &[Option<String>]) -> Option<String> {
    let [only] = heard else { return None };
    // Written so that a NaN fails every one of them.
    let clear = only.confidence >= PHRASE_CONFIDENCE
        && only.weakest_word >= WORD_CONFIDENCE
        && only.rival.is_none_or(|rival| only.confidence - rival >= LEAD);
    if !clear {
        return None;
    }
    answers.get(only.phrase?)?.clone()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn phrases(list: &[&str]) -> Vec<String> {
        list.iter().map(|s| s.to_string()).collect()
    }

    const CLEAR: Heard = Heard { phrase: Some(0), confidence: 0.93, weakest_word: 0.9, rival: None };

    #[test]
    fn a_clear_phrase_is_answered_as_the_caller_wrote_it() {
        let v = Vocabulary::new(&phrases(&["Turn on T-Shirt.", "mute", "mute"])).unwrap();
        assert_eq!(v.words, ["turn on t shirt", "mute"]);
        assert_eq!(decide(&[CLEAR], &v.answers).as_deref(), Some("Turn on T-Shirt."));
        assert_eq!(decide(&[Heard { phrase: Some(1), ..CLEAR }], &v.answers).as_deref(), Some("mute"));
    }

    #[test]
    fn anything_but_one_clear_phrase_goes_to_the_worker() {
        let answers = [Some("mute".to_string()), None];
        for heard in [
            vec![],
            vec![CLEAR, CLEAR],
            vec![CLEAR, Heard { phrase: None, ..CLEAR }],
            vec![Heard { phrase: None, ..CLEAR }],
            vec![Heard { phrase: Some(1), ..CLEAR }],
            vec![Heard { phrase: Some(2), ..CLEAR }],
            vec![Heard { confidence: 0.79, ..CLEAR }],
            vec![Heard { confidence: f32::NAN, ..CLEAR }],
            vec![Heard { weakest_word: 0.5, ..CLEAR }],
            vec![Heard { weakest_word: f32::NAN, ..CLEAR }],
            vec![Heard { rival: Some(0.9), ..CLEAR }],
            vec![Heard { rival: Some(f32::NAN), ..CLEAR }],
        ] {
            assert_eq!(decide(&heard, &answers), None, "{heard:?}");
        }
        assert!(decide(&[Heard { rival: Some(0.5), ..CLEAR }], &answers).is_some());
    }

    #[test]
    fn phrases_said_alike_or_cut_short_have_no_answer() {
        let v = Vocabulary::new(&phrases(&["turn on hat", "Turn on Hat", "mute", "wave", "wave 2", "waves"])).unwrap();
        assert_eq!(v.words, ["turn on hat", "mute", "wave", "waves"]);
        assert_eq!(v.answers, [None, Some("mute".into()), None, Some("waves".into())]);
    }

    #[test]
    fn an_unsupported_name_withholds_the_phrase_inside_it() {
        for (short, long) in [
            ("turn shirt on", "turn shirt 2 on"),
            ("turn shirt on", "turn shirt2 on"),
            ("turn shirt on", "turn 2 shirt on"),
            ("toggle shirt", "toggle shirt 2"),
            ("shirt", "2 shirt"),
            ("turn shirt on", "turn shirt \u{2764} on"),
        ] {
            let v = Vocabulary::new(&phrases(&[short, long, "mute", "turn shirt off"])).unwrap();
            assert_eq!(v.words, [short, "mute", "turn shirt off"], "{long}");
            assert_eq!(v.answers, [None, Some("mute".into()), Some("turn shirt off".into())], "{long}");
        }
    }

    #[test]
    fn only_plain_words_reach_the_engine() {
        let bad = [
            "",
            " ",
            "<grammar/>",
            "a & b",
            "hat 2",
            "帽子",
            "caf\u{e9}",
            "a\0b",
            "a\nb",
            "'",
            "/a/b;",
            &"a".repeat(97),
        ];
        assert_eq!(Vocabulary::new(&phrases(&bad)), None);
        assert_eq!(Vocabulary::new(&[]), None);
        assert_eq!(Vocabulary::new(&vec!["mute".to_string(); MAX_PHRASES + 1]), None);
        assert_eq!(Vocabulary::new(&phrases(&["don't  move", "hat 2"])).unwrap().words, ["don't move"]);
    }

    #[test]
    fn only_whole_samples_of_a_command_s_length_are_usable() {
        assert!(usable(&[0; 6_400]) && usable(&[0; 256_000]));
        assert!(!usable(&[]) && !usable(&[0; 6_398]) && !usable(&[0; 6_401]) && !usable(&[0; 256_002]));
    }

    // Holds with and without a recognizer on the PC, so it runs everywhere CI does.
    #[tokio::test]
    async fn silence_and_unusable_input_are_not_commands() {
        warm();
        assert_eq!(recognize(&[0; 32_000], &phrases(&["mute"])).await, None);
        assert_eq!(recognize(&[0; 3], &phrases(&["mute"])).await, None);
        assert_eq!(recognize(&[0; 32_000], &[]).await, None);
    }
}
