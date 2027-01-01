use super::*;
use crate::update::voice_transport;
use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};

#[test]
fn tray_stops_saying_listening_when_the_connection_or_game_ends() {
    let mut state = State { on: true, ..Default::default() };
    assert_eq!(idle_status(&state), Some("Waiting for connection"));
    state.connection = Some(Config::default());
    assert_eq!(idle_status(&state), Some("Waiting for VRChat"));
    state.game_control = true;
    assert_eq!(idle_status(&state), None);
    state.game_control = false;
    state.running = true;
    assert_eq!(idle_status(&state), None);
    state.on = false;
    state.connection = None;
    assert_eq!(idle_status(&state), None);
}

fn example() -> Options {
    serde_json::from_str(include_str!("example.json")).unwrap()
}

#[test]
fn no_service_or_model_is_needed_for_shortcuts() {
    let o = example();
    assert!(!o.enabled && !o.allow_ai && o.capture.wake_model.is_empty());
    assert_eq!(validate(&o), Ok(()));
    let mut o = o;
    o.enabled = true;
    assert!(validate(&o).is_err());
    o.token = "x".repeat(32);
    assert_eq!(validate(&o), Ok(()));
    o.worker = "https://user@my.host".into();
    assert!(validate(&o).is_err());
}
#[test]
fn legacy_account_ids_work_without_permitting_path_components_or_short_avatar_ids() {
    let mut o = example();
    let (_, profile) = o.accounts.pop_first().unwrap();
    o.accounts.insert("Ab3dEf7h9J".into(), profile);
    assert_eq!(validate(&o), Ok(()));
    assert!(!commands::valid_id("Ab3dEf7h9J", "avtr_"));
    for bad in ["../badname", "123456789", "abcd:efghi", "A12345678/"] {
        assert!(!commands::valid_id(bad, "usr_"));
    }
}

#[test]
fn only_numeric_loopback_can_receive_cleartext_speech() {
    for (url, ok) in [
        ("http://127.0.0.1:8050", true),
        ("http://[::1]", true),
        ("http://voice.lan", false),
        ("http://127.0.0.1.example.org", false),
        ("https://voice.example.org", true),
        ("file:///voice", false),
    ] {
        assert_eq!(voice_transport(&url::Url::parse(url).unwrap()), ok);
    }
}

pub(super) async fn receive(socket: &mut tokio::net::TcpStream) -> (String, Value) {
    let mut bytes = Vec::new();
    let headers = loop {
        assert!(socket.read_buf(&mut bytes).await.unwrap() > 0);
        if let Some(n) = bytes.windows(4).position(|w| w == b"\r\n\r\n") {
            break n + 4;
        }
    };
    let text = String::from_utf8_lossy(&bytes[..headers]).into_owned();
    let length = text
        .lines()
        .find_map(|line| line.strip_prefix("Content-Length: "))
        .map(|v| v.parse::<usize>().unwrap())
        .unwrap_or(0);
    while bytes.len() < headers + length {
        assert!(socket.read_buf(&mut bytes).await.unwrap() > 0);
    }
    (text, if length == 0 { Value::Null } else { serde_json::from_slice(&bytes[headers..]).unwrap() })
}
pub(super) async fn reply(mut socket: tokio::net::TcpStream, body: Value) {
    let s = body.to_string();
    let answer = format!("HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{s}", s.len());
    socket.write_all(answer.as_bytes()).await.unwrap();
}

#[tokio::test]
async fn answers_need_consent_and_carry_no_action_or_account() {
    let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let mut o = example();
    o.worker = format!("http://{}", listener.local_addr().unwrap());
    o.token = "t".repeat(32);
    o.assistant = true;
    o.conversation = true;
    o.allow_ai = false;
    assert_eq!(commands::discovery::answer(&o, "Why?").await, Err("Conversation is off."));
    o.allow_ai = true;
    let fake = tokio::spawn(async move {
        for result in [json!({"text":"Hello!"}), json!({"text":"Hello!","id":0})] {
            let (mut socket, _) = listener.accept().await.unwrap();
            let (headers, body) = receive(&mut socket).await;
            assert!(headers.starts_with("POST /v1/answer "));
            assert_eq!(body, json!({"allowAi":true,"text":"Why?"}));
            reply(socket, result).await;
        }
    });
    assert_eq!(commands::discovery::answer(&o, "Why?").await.unwrap(), "Hello!");
    assert!(commands::discovery::answer(&o, "Why?").await.is_err());
    fake.await.unwrap();
}

#[tokio::test]
async fn waiting_for_a_world_allows_only_opted_in_conversation() {
    let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let mut o = example();
    o.worker = format!("http://{}", listener.local_addr().unwrap());
    o.token = "t".repeat(32);
    o.assistant = true;
    o.game_control = true;
    o.conversation = true;
    o.allow_ai = true;
    let c = Config {
        client_id: "pc".into(),
        server_address: o.worker.clone(),
        bearer_token: "server-only".into(),
        ..Default::default()
    };
    let fake = tokio::spawn(async move {
        for question in ["Why is the sky blue?", "Close VRChat"] {
            let (mut socket, _) = listener.accept().await.unwrap();
            assert!(receive(&mut socket).await.0.starts_with("GET /1/voice/pc/context "));
            socket.write_all(b"HTTP/1.1 409 Conflict\r\nContent-Length: 0\r\nConnection: close\r\n\r\n").await.unwrap();
            drop(socket);
            let (mut socket, _) = listener.accept().await.unwrap();
            assert!(receive(&mut socket).await.0.starts_with("POST /v1/rehearse "));
            reply(socket, json!({"transcript":question})).await;
            if question.starts_with("Why") {
                let (mut socket, _) = listener.accept().await.unwrap();
                assert!(receive(&mut socket).await.0.starts_with("POST /v1/answer "));
                reply(socket, json!({"text":"Scattering."})).await;
            }
        }
    });
    let (send, mut rx) = mpsc::channel(2);
    let mut session = Session::default();
    for expected in ["Scattering.", "I need a verified world before I can control the game."] {
        send.send(vec![1, 0, 2, 0]).await.unwrap();
        assert_eq!(session.utterance(&o, &c, &mut rx).await.unwrap(), expected);
    }
    fake.await.unwrap();
}

async fn spoken_command(change_at: Option<usize>) {
    let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let mut o = example();
    o.enabled = true;
    o.worker = format!("http://{}", listener.local_addr().unwrap());
    o.token = "local-worker-only".repeat(2);
    let c = Config {
        client_id: "my pc".into(),
        server_address: o.worker.clone(),
        bearer_token: "server-only".into(),
        ..Default::default()
    };
    let account = o.accounts.keys().next().unwrap().clone();
    let fake = tokio::spawn(async move {
        for step in 0..change_at.map_or(6, |step| step + 1) {
            let (mut socket, _) = listener.accept().await.unwrap();
            let (header, body) = receive(&mut socket).await;
            if step == 3 {
                assert!(header.starts_with("POST /v1/command "));
                assert!(header.contains("Authorization: Bearer local-worker-only"));
                assert!(!header.contains("server-only"));
                assert!(!body.to_string().contains("usr_") && !body.to_string().contains("avtr_"));
                assert_eq!(body["allowAi"], false);
                assert_eq!(body["audio"], "AQACAA==");
                let choices = body["choices"].as_array().unwrap();
                assert!(!choices.iter().any(|x| x["phrase"] == "confirm save"));
                let id = &choices.iter().find(|x| x["phrase"] == "wear Ember").unwrap()["id"];
                reply(socket, json!({"id":id})).await;
            } else {
                assert!(header.contains("VrcxToken: server-only"));
                assert!(!header.contains("local-worker-only"));
                if step == 5 {
                    assert!(header.starts_with("POST /1/voice/my%20pc/command "));
                    assert_eq!(body["action"], "wear");
                    assert_eq!(body["session"], "room");
                    assert_eq!(body["accountId"], account);
                    assert_eq!(body["avatarId"], "avtr_00000000-0000-0000-0000-000000000001");
                    assert!(body.get("audio").is_none());
                    reply(socket, json!({"message":"Changed"})).await;
                } else {
                    assert!(header.starts_with("GET /1/voice/my%20pc/context "));
                    reply(socket,json!({"accountId":account,"restricted":false,"session":if Some(step) == change_at{"other"}else{"room"}})).await;
                }
            }
        }
    });
    let (tx, mut rx) = mpsc::channel(2);
    // A second trigger follows a silent first one.
    tx.send(vec![]).await.unwrap();
    tx.send(vec![1, 0, 2, 0]).await.unwrap();
    let result =
        tokio::time::timeout(Duration::from_secs(5), Session::default().utterance(&o, &c, &mut rx)).await.unwrap();
    fake.await.unwrap();
    if change_at.is_some() {
        assert_eq!(result, Err("Game or avatar changed. Try again."));
    } else {
        assert_eq!(result.unwrap(), "Changed");
    }
}
#[tokio::test]
async fn speech_and_action_use_separate_credentials_and_bodies() {
    spoken_command(None).await
}
#[tokio::test]
async fn a_room_change_while_recognizing_drops_the_command() {
    spoken_command(Some(4)).await
}
#[tokio::test]
async fn changing_room_during_capture_never_sends_audio() {
    spoken_command(Some(2)).await
}

#[tokio::test]
async fn rehearsal_discloses_only_audio_and_language_and_cannot_execute_actions() {
    let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let mut o = example();
    o.worker = format!("http://{}", listener.local_addr().unwrap());
    o.token = "t".repeat(32);
    o.allow_ai = true;
    let fake = tokio::spawn(async move {
        for response in [
            json!({"transcript":"Wear Amber."}),
            json!({"transcript":null}),
            json!({"id":0}),
            json!({"transcript":"bad\u{1b}["}),
        ] {
            let (mut socket, _) = listener.accept().await.unwrap();
            let (headers, body) = receive(&mut socket).await;
            assert!(headers.starts_with("POST /v1/rehearse "));
            assert!(headers.contains("Authorization: Bearer "));
            assert_eq!(body, json!({"language":"auto","audio":"AQACAA=="}));
            reply(socket, response).await;
        }
    });
    assert_eq!(training::rehearse(&o, &[1, 2]).await.unwrap(), "Wear Amber.");
    for _ in 0..3 {
        assert!(training::rehearse(&o, &[1, 2]).await.is_err());
    }
    fake.await.unwrap();
}
