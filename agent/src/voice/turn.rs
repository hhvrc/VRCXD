//! One contextual question. The worker transcribes the clip and may answer it from the read-only data
//! it is set up with. An answer is only shown and spoken: nothing here can become a command.
use super::{
    Options, speech,
    training::{self, RECOGNITION_TIMEOUT},
};
use crate::update::{Auth, request, response_status};
use base64::{Engine as _, engine::general_purpose::STANDARD};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{
    sync::Mutex,
    time::{Duration, Instant},
};

type Result<T> = std::result::Result<T, &'static str>;

pub(super) const NO_ANSWER: &str = "I couldn't get an answer from the voice worker.";
/// The longest audio a worker may send, in base64, and the text and JSON around it.
const MAX: usize = speech::MAX.div_ceil(3) * 4 + 8192;

/// The last worker that did not know `includeHeard`, and when it said so. It is asked again after a
/// while, as it can be updated while the agent runs.
static WITHOUT_HEARD: Mutex<Option<(String, Instant)>> = Mutex::new(None);
const ASK_AGAIN: Duration = Duration::from_secs(600);

#[derive(Debug, PartialEq)]
pub(super) enum Turn {
    /// Not a question for the worker. The words go through the command pipeline as usual.
    Transcript(Option<String>),
    Answer {
        text: String,
        /// Its speech, when the worker sent any that can be played.
        audio: Option<Vec<u8>>,
        /// What was said, to be compared with the configured phrases and nothing else. An older worker
        /// does not send it.
        heard: Option<String>,
        ticket: Option<String>,
    },
}

pub(super) fn valid_answer(text: &str) -> bool {
    !text.trim().is_empty() && text.chars().count() <= 360 && !text.chars().any(char::is_control)
}

/// None is a worker from before contextual turns, which can still transcribe.
pub(super) async fn ask(o: &Options, pcm: &[u8], avatar: Option<Value>, continuation: bool) -> Result<Option<Turn>> {
    let mut body = json!({
        "audio": STANDARD.encode(pcm),
        "language": if o.language.is_empty() { "auto" } else { &o.language },
        "allowAi": true,
        "speak": o.heart_voice,
    });
    let legacy = body.to_string();
    if let Some(avatar) = avatar {
        body["liveAvatar"] = avatar;
    }
    if continuation {
        body["continuation"] = true.into();
    }
    let old = |last: &Option<(String, Instant)>| {
        last.as_ref().is_some_and(|(worker, at)| *worker == o.worker && at.elapsed() < ASK_AGAIN)
    };
    let include = !old(&WITHOUT_HEARD.lock().unwrap_or_else(|e| e.into_inner()));
    let send =
        |body: String| async move { request(&o.worker, "v1/turn", Auth::Voice(&o.token), Some(&body), MAX).await };
    let reply = tokio::time::timeout(Duration::from_secs(42), async {
        if !include {
            return send(legacy).await;
        }
        let plain = legacy;
        body["includeHeard"] = true.into();
        let reply = send(body.to_string()).await;
        // An older worker refuses the unknown field before it listens to the clip, so nothing is
        // transcribed twice. Every other failure is final.
        if !reply.as_ref().is_err_and(|error| response_status(error) == Some(400)) {
            return reply;
        }
        let reply = send(plain).await;
        if reply.is_ok() {
            *WITHOUT_HEARD.lock().unwrap_or_else(|e| e.into_inner()) = Some((o.worker.clone(), Instant::now()));
        }
        reply
    })
    .await
    .map_err(|_| RECOGNITION_TIMEOUT)?;
    match reply {
        Ok(bytes) => parse(&bytes).map(Some),
        Err(error) if response_status(&error) == Some(404) => Ok(None),
        Err(error) => Err(training::rehearsal_error(&error)),
    }
}

fn valid_ticket(id: &str) -> bool {
    id.len() == 32 && id.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

#[derive(Deserialize)]
#[serde(tag = "state", rename_all = "lowercase", deny_unknown_fields)]
pub(super) enum Research {
    Waiting,
    Gone,
    Ready { text: String },
}

pub(super) async fn poll(o: &Options, ticket: &str) -> Result<Research> {
    let body = json!({"allowAi":true, "poll":ticket}).to_string();
    let bytes = tokio::time::timeout(
        Duration::from_secs(2),
        request(&o.worker, "v1/turn", Auth::Voice(&o.token), Some(&body), 8192),
    )
    .await
    .map_err(|_| NO_ANSWER)?
    .map_err(|_| NO_ANSWER)?;
    match serde_json::from_slice(&bytes).map_err(|_| NO_ANSWER)? {
        Research::Ready { text } if !valid_answer(&text) => Err(NO_ANSWER),
        result => Ok(result),
    }
}

fn parse(bytes: &[u8]) -> Result<Turn> {
    #[derive(Deserialize)]
    #[serde(untagged, deny_unknown_fields)]
    enum Response {
        Transcript {
            transcript: Value,
        },
        Answer {
            text: String,
            #[serde(default)]
            pcm: Value,
            #[serde(default)]
            heard: Value,
            ticket: Option<String>,
        },
    }
    match serde_json::from_slice(bytes).map_err(|_| NO_ANSWER)? {
        Response::Transcript { transcript } => training::clean_transcript(transcript).map(Turn::Transcript),
        Response::Answer { text, pcm, heard, ticket }
            if valid_answer(&text) && ticket.as_deref().is_none_or(valid_ticket) =>
        {
            // Bad audio does not cost the answer. It is then spoken as any other reply.
            let audio = pcm.as_str().and_then(|s| STANDARD.decode(s).ok()).filter(|pcm| speech::playable(pcm));
            Ok(Turn::Answer { text, audio, heard: training::clean_transcript(heard)?, ticket })
        }
        Response::Answer { .. } => Err(NO_ANSWER),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_reply_is_either_a_transcript_or_an_answer() {
        let read = |v: Value| parse(v.to_string().as_bytes());
        assert_eq!(read(json!({"transcript":"Wear Ember."})), Ok(Turn::Transcript(Some("Wear Ember.".into()))));
        assert_eq!(read(json!({"transcript":null})), Ok(Turn::Transcript(None)));
        assert_eq!(
            read(json!({"text":"Hi.","pcm":"AQACAA=="})),
            Ok(Turn::Answer { text: "Hi.".into(), audio: Some(vec![1, 0, 2, 0]), heard: None, ticket: None })
        );
        assert_eq!(
            read(json!({"text":"Hi.","pcm":null,"heard":" Hello? "})),
            Ok(Turn::Answer { text: "Hi.".into(), audio: None, heard: Some("Hello?".into()), ticket: None })
        );
        for bad in [
            json!({}),
            json!({"transcript":"wear Ember","text":"Hi.","pcm":null}),
            json!({"text":"Hi.","pcm":null,"action":"wear"}),
            json!({"text":" ","pcm":null}),
            json!({"text":"x".repeat(361),"pcm":null}),
            json!({"text":"bad\u{1b}[","pcm":null}),
            json!({"transcript":"bad\u{202e}"}),
            json!({"transcript":1}),
            json!({"transcript":"wear Ember","heard":"wear Ember"}),
            json!({"text":"Hi.","pcm":null,"heard":1}),
            json!({"text":"Hi.","pcm":null,"heard":"bad\u{202e}"}),
            json!({"pcm":"AQACAA=="}),
        ] {
            assert!(read(bad.clone()).is_err(), "{bad}");
        }
    }

    #[test]
    fn unusable_audio_leaves_the_answer_to_be_spoken_another_way() {
        for pcm in [json!(null), json!(""), json!("!"), json!("AQ=="), json!(1)] {
            let reply = json!({"text":"Hi.","pcm":pcm}).to_string();
            assert_eq!(
                parse(reply.as_bytes()),
                Ok(Turn::Answer { text: "Hi.".into(), audio: None, heard: None, ticket: None })
            );
        }
        assert_eq!(
            parse(br#"{"text":"Hi."}"#),
            Ok(Turn::Answer { text: "Hi.".into(), audio: None, heard: None, ticket: None })
        );
        // The longest speech that can be played also fits in the reply.
        let longest = json!({"text":"x".repeat(360),"pcm":STANDARD.encode(vec![0; speech::MAX])}).to_string();
        assert!(longest.len() <= MAX && matches!(parse(longest.as_bytes()), Ok(Turn::Answer { audio: Some(_), .. })));
    }
}
