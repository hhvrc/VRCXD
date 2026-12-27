//! Voice is a local opt-in. Server settings cannot start a microphone. A clip belongs to the
//! connection and room in which it began, even if the NAS answers after a reconnect.
mod capture;
mod commands;
mod local;
mod osc;
pub(crate) mod settings;
mod speech;
#[cfg(test)]
mod tests;
pub(super) mod training;
mod turn;

use crate::{config::Config, game::GameStatus, platform, vr::hmd};
use capture::{CaptureConfig, Control};
use commands::{Profile, Session};
use serde::Deserialize;
use std::{
    collections::BTreeMap,
    path::PathBuf,
    process::ExitCode,
    sync::{Mutex, OnceLock},
    time::Duration,
};
use tokio::sync::{mpsc, watch};

#[derive(Deserialize, serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct Options {
    #[serde(default)]
    enabled: bool,
    #[serde(default)]
    allow_ai: bool,
    #[serde(default)]
    game_control: bool,
    #[serde(default)]
    quick_controls: bool,
    #[serde(default)]
    local_commands: bool,
    #[serde(default)]
    live_editor: bool,
    #[serde(default)]
    server_profiles: bool,
    #[serde(default)]
    discover_names: bool,
    #[serde(default)]
    assistant: bool,
    #[serde(default)]
    conversation: bool,
    #[serde(default)]
    continue_listening: bool,
    #[serde(default)]
    share_avatar: bool,
    /// Lets the worker answer from the data it holds for the account. See `discovery::contextual`.
    #[serde(default)]
    contextual: bool,
    #[serde(default)]
    heart_voice: bool,
    #[serde(default)]
    worker: String,
    #[serde(default)]
    token: String,
    #[serde(default)]
    language: String,
    #[serde(default)]
    hotkey: Option<String>,
    #[serde(default)]
    capture: CaptureConfig,
    accounts: BTreeMap<String, Profile>,
}

fn path() -> PathBuf {
    platform::data_dir().join("voice.json")
}
fn disabled() -> PathBuf {
    platform::data_dir().join("voice.disabled")
}

fn validate(o: &Options) -> Result<(), &'static str> {
    if !o.enabled {
        return if o.accounts.is_empty() { Ok(()) } else { validate_accounts(o) };
    }
    validate_worker(o)?;
    validate_accounts(o)
}

fn validate_worker(o: &Options) -> Result<(), &'static str> {
    let u = url::Url::parse(&o.worker).map_err(|_| "Set the voice worker HTTPS address.")?;
    if !crate::update::voice_transport(&u)
        || !u.username().is_empty()
        || u.password().is_some()
        || u.query().is_some()
        || u.fragment().is_some()
        || u.host_str().is_none()
    {
        return Err("Use HTTPS or local loopback HTTP without credentials or query parameters.");
    }
    if o.token.trim().len() < 32 || !o.token.bytes().all(|b| b.is_ascii_graphic()) {
        return Err("Set a separate voice token of at least 32 characters.");
    }
    if o.language.len() > 12 || !o.language.bytes().all(|b| b.is_ascii_alphabetic() || b == b'-') {
        return Err("Invalid speech language.");
    }
    Ok(())
}
fn validate_accounts(o: &Options) -> Result<(), &'static str> {
    if o.accounts.is_empty() {
        return Err("Configure a VRChat account.");
    }
    for (id, p) in &o.accounts {
        if !commands::valid_id(id, "usr_") {
            return Err("Invalid voice account ID.");
        }
        p.validate()?;
    }
    Ok(())
}

fn load() -> Result<Options, &'static str> {
    let s = std::fs::read(path()).map_err(|_| "Cannot read voice.json.")?;
    let o: Options = serde_json::from_slice(&s).map_err(|_| "Invalid voice.json.")?;
    validate(&o)?;
    Ok(o)
}

pub fn setup() -> ExitCode {
    let file = path();
    println!("Voice settings: {}", file.display());
    if !file.exists() {
        let create = || -> std::io::Result<()> {
            use std::io::Write;
            std::fs::create_dir_all(platform::data_dir())?;
            let mut opts = std::fs::OpenOptions::new();
            #[cfg(unix)]
            {
                use std::os::unix::fs::OpenOptionsExt;
                opts.mode(0o600);
            }
            opts.write(true).create_new(true).open(&file)?.write_all(include_bytes!("example.json"))
        };
        if let Err(e) = create() {
            eprintln!("Could not create voice.json: {e}");
            return ExitCode::FAILURE;
        }
        println!("Created a disabled example. Edit it locally, validate with voice-setup and restart the agent.");
        return ExitCode::SUCCESS;
    }
    match load() {
        Ok(mut o) => {
            match training::Training::read(&training::file()) {
                Ok(t) => {
                    let saved = o.capture.clone();
                    let active = t.apply(&mut o);
                    if (saved.noise_floor, saved.silence_ms, saved.threshold)
                        != (o.capture.noise_floor, o.capture.silence_ms, o.capture.threshold)
                    {
                        println!("Calibration overrides the manual microphone settings.");
                    }
                    println!("{} of {} learned phrases active.", active.iter().filter(|v| **v).count(), active.len());
                }
                Err(e) => {
                    eprintln!("{e} Run voice-train and choose reset.");
                    return ExitCode::FAILURE;
                }
            }
            println!("Valid voice settings, enabled: {}. Restart after edits.", o.enabled && !disabled().exists());
            ExitCode::SUCCESS
        }
        Err(e) => {
            eprintln!("{e}");
            ExitCode::FAILURE
        }
    }
}

#[derive(Clone, Default)]
struct State {
    on: bool,
    running: bool,
    game_control: bool,
    connection: Option<Config>,
    push: bool,
    cancellations: u64,
    calibrating: bool,
}
struct Local {
    state: watch::Sender<State>,
    hotkey: Option<String>,
}
static LOCAL: OnceLock<Local> = OnceLock::new();
static STATUS: Mutex<String> = Mutex::new(String::new());

pub fn configured() -> bool {
    LOCAL.get().is_some()
}
pub fn hotkey() -> Option<String> {
    LOCAL.get()?.hotkey.clone()
}
pub fn enabled() -> bool {
    LOCAL.get().is_some_and(|l| l.state.borrow().on)
}
fn idle_status(state: &State) -> Option<&'static str> {
    if !state.on {
        None
    } else if state.connection.is_none() {
        Some("Waiting for connection")
    } else if !state.running && !state.game_control {
        Some("Waiting for VRChat")
    } else {
        None
    }
}
pub fn status() -> String {
    STATUS.lock().unwrap_or_else(|e| e.into_inner()).clone()
}
fn feedback(message: &str) {
    let msg: String = message.chars().filter(|c| !c.is_control()).take(160).collect();
    STATUS.lock().unwrap_or_else(|e| e.into_inner()).clone_from(&msg);
    crate::tray::refresh_voice();
    crate::vr::wrist::voice_feedback(&msg);
    hmd::push(
        "Voice".into(),
        msg,
        vec![],
        Duration::from_secs(4),
        hmd::Style { position: "bottomCenter".into(), dark: true, opacity: 1.0 },
    );
}

pub fn set_enabled(on: bool) {
    let Some(local) = LOCAL.get() else { return };
    let saved = if on {
        std::fs::remove_file(disabled())
            .or_else(|e| if e.kind() == std::io::ErrorKind::NotFound { Ok(()) } else { Err(e) })
    } else {
        std::fs::write(disabled(), b"off")
    };
    local.state.send_modify(|s| {
        s.on = on && saved.is_ok();
        s.push = false
    });
    feedback(if saved.is_err() {
        "Mic off. Could not save preference."
    } else if on {
        "Voice enabled"
    } else {
        "Microphone off"
    });
}
pub fn push() {
    if let Some(local) = LOCAL.get()
        && (local.state.is_closed()
            || !local.state.send_if_modified(|s| {
                if !s.on || s.calibrating || (!s.running && !s.game_control) || s.connection.is_none() {
                    return false;
                }
                s.push = true;
                true
            }))
    {
        feedback("Enable voice and connect a running game first.")
    }
}
pub fn cancel() {
    if let Some(local) = LOCAL.get() {
        local.state.send_modify(|s| {
            s.push = false;
            s.cancellations = s.cancellations.wrapping_add(1);
        });
        feedback("Cancelled");
    }
}
pub fn connection(c: Option<&Config>) {
    if let Some(local) = LOCAL.get() {
        local.state.send_modify(|s| {
            s.connection = c.cloned();
            s.push = false
        });
    }
}
pub struct Guard(watch::Sender<Control>);
impl Drop for Guard {
    fn drop(&mut self) {
        self.0.send_replace(Control::Stop);
    }
}

pub fn start(mut game: watch::Receiver<GameStatus>) -> Option<Guard> {
    if !path().exists() {
        return None;
    }
    let mut options = load().map_err(|why| tracing::warn!("Voice disabled: {why}")).ok()?;
    if !options.enabled {
        return None;
    }
    match training::Training::read(&training::file()) {
        Ok(mut training) => {
            if options.server_profiles {
                training.ignore_local_phrases();
            }
            let inactive = training.apply(&mut options).into_iter().filter(|v| !v).count();
            if inactive > 0 {
                tracing::warn!(inactive, "Review inactive corrections with voice-train");
            }
        }
        Err(reason) => {
            tracing::warn!("Voice disabled: {reason}");
            return None;
        }
    }
    capture::headset(&game.borrow());
    let (state, mut updates) = watch::channel(State {
        on: !disabled().exists(),
        running: game.borrow_and_update().running,
        game_control: options.game_control,
        ..Default::default()
    });
    let (control, rx) = watch::channel(Control::Disabled);
    let (clips, mut audio) = mpsc::channel(2);
    let mic = options.capture.clone();
    std::thread::Builder::new()
        .name("voice".into())
        .spawn(move || capture::run(mic, rx, clips))
        .map_err(|_| tracing::warn!("Cannot start voice capture worker"))
        .ok()?;
    LOCAL.set(Local { state: state.clone(), hotkey: options.hotkey.clone() }).ok()?;
    tokio::spawn(async move {
        while game.changed().await.is_ok() {
            capture::headset(&game.borrow());
            let running = game.borrow_and_update().running;
            state.send_if_modified(|s| {
                if running == s.running {
                    return false;
                }
                s.running = running;
                s.push = false;
                true
            });
        }
    });
    let send = control.clone();
    tokio::spawn(async move {
        let mut session = Session::default();
        let mut pending = None;
        loop {
            let mut current = updates.borrow_and_update().clone();
            current.on &= !current.calibrating;
            while audio.try_recv().is_ok() {}
            if let Some(message) = idle_status(&current) {
                *STATUS.lock().unwrap_or_else(|e| e.into_inner()) = message.to_owned();
                crate::tray::refresh_voice();
            } else if current.on && matches!(status().as_str(), "Waiting for connection" | "Waiting for VRChat") {
                STATUS.lock().unwrap_or_else(|e| e.into_inner()).clear();
                crate::tray::refresh_voice();
            }
            if !current.on || (!current.running && !current.game_control) || current.connection.is_none() {
                session = Session::default();
            } else if !current.push {
                session.cancel_pending();
            }
            if let Some(config) = current.connection.filter(|_| current.on && (current.running || current.game_control))
            {
                if config.bearer_token.trim() == options.token.trim() {
                    feedback("Use a separate voice worker token");
                } else {
                    send.send_replace(if current.push { Control::Push } else { Control::Listen });
                    tokio::select! {
                        biased;
                        _ = updates.changed() => {
                            let next = updates.borrow();
                            if !next.on || next.calibrating || next.cancellations != current.cancellations {
                                pending = None;
                            }
                            if !next.push { send.send_replace(Control::Disabled); }
                            continue
                        }
                        _ = listen(&options, &config, &mut audio, &mut session, &send, &mut pending, current.running) => {
                            feedback("Voice capture stopped");
                            break;
                        }
                    }
                }
            }
            send.send_replace(Control::Disabled);
            if updates.changed().await.is_err() {
                break;
            }
        }
    });
    Some(Guard(control))
}

// Automatic clips only enter the question endpoint. Even a configured shortcut cannot run here.
async fn followups(
    o: &Options,
    c: &Config,
    audio: &mut mpsc::Receiver<Vec<u8>>,
    session: &Session,
    control: &watch::Sender<Control>,
    pending: &mut Option<(String, std::time::Instant)>,
) {
    for _ in 0..3 {
        tokio::time::sleep(Duration::from_millis(280)).await;
        while audio.try_recv().is_ok() {}
        control.send_replace(Control::Followup);
        feedback("Listening for a follow-up…");
        let result = tokio::time::timeout(Duration::from_secs(15), audio.recv()).await;
        control.send_replace(Control::Disabled);
        let Ok(Some(clip)) = result else { break };
        if clip.len() < 2 || !clip.len().is_multiple_of(2) {
            break;
        }
        feedback("Thinking…");
        match session.continuation(o, c, &clip).await {
            Ok(Some(turn::Turn::Answer { text, audio: reply, ticket, .. })) => {
                feedback(&text);
                if !speech::reply(o, &text, reply).await {
                    break;
                }
                if let Some(id) = ticket {
                    *pending = Some((id, std::time::Instant::now()));
                    break;
                }
            }
            Ok(Some(turn::Turn::Transcript(Some(_)))) => {
                let hint = "Use the wake word or hotkey for game commands.";
                feedback(hint);
                speech::say(o, hint).await;
                return;
            }
            Err(error) => {
                feedback(error);
                return;
            }
            _ => break,
        }
    }
    feedback("Follow-up closed. Waiting for wake word.");
}

async fn listen(
    o: &Options,
    c: &Config,
    audio: &mut mpsc::Receiver<Vec<u8>>,
    session: &mut Session,
    control: &watch::Sender<Control>,
    pending: &mut Option<(String, std::time::Instant)>,
    running: bool,
) {
    let editor = running && o.live_editor && o.quick_controls && o.server_profiles;
    if o.local_commands && o.quick_controls && running {
        local::warm();
    }
    let mut next = tokio::time::Instant::now();
    let mut poll_at = next;
    loop {
        let waiting = session.waiting();
        let begin = tokio::select! {
            biased;
            clip = audio.recv() => match clip {
                Some(clip) => clip,
                None => break,
            },
            report = async {
                tokio::time::sleep_until(next).await;
                tokio::time::timeout(Duration::from_secs(2), session.report(o,c)).await
            }, if editor && (pending.is_none() || next < poll_at) => {
                let mut delay = 5;
                if let Ok(Ok((ctx, exchange))) = report {
                    delay = if exchange.active { 1 } else { 3 };
                    // Once collected, finish a write before handling the next voice command.
                    if !matches!(tokio::time::timeout(Duration::from_secs(5), session.accept(c,ctx,exchange)).await, Ok(Ok(()))) {
                        session.record("editor","Could not complete the request");
                    }
                }
                next = tokio::time::Instant::now() + Duration::from_secs(delay);
                continue;
            }
            // A new command can interrupt any network wait. Polling a ticket again is safe.
            result = async {
                let (ticket, started) = pending.as_ref()?;
                tokio::time::sleep_until(poll_at).await;
                if started.elapsed() >= Duration::from_secs(150) {
                    return None;
                }
                if waiting {
                    return Some(Ok(turn::Research::Waiting));
                }
                Some(turn::poll(o, ticket).await)
            }, if pending.is_some() => {
                poll_at = tokio::time::Instant::now() + Duration::from_secs(2);
                match result {
                    None => {
                        *pending = None;
                        feedback("Hermes timed out");
                    }
                    Some(Ok(turn::Research::Waiting) | Err(_)) => {}
                    Some(Ok(turn::Research::Gone)) => *pending = None,
                    Some(Ok(turn::Research::Ready { text })) => {
                        *pending = None;
                        feedback(&text);
                        speech::say(o, &text).await;
                        while audio.try_recv().is_ok() {}
                    }
                }
                continue;
            }
        };
        if !begin.is_empty() {
            continue;
        }
        feedback("Listening…");
        let result = tokio::time::timeout(Duration::from_secs(60), session.trigger(o, c, audio)).await;
        session.record("voice", if matches!(result, Ok(Ok(_))) { "Turn complete" } else { "Turn failed" });
        let prompt = session.followup();
        let answered = session.answered();
        // Taken whatever the result is, so that an answer is never spoken for a later one.
        let answer = session.answer_audio();
        if let Some(ticket) = session.research_ticket()
            && result.as_ref().is_ok_and(|r| r.is_ok())
        {
            *pending = Some((ticket, std::time::Instant::now()));
        }
        let speak = o.assistant && !prompt;
        match result {
            Ok(Ok(msg)) => {
                feedback(&msg);
                if speak {
                    let follow =
                        answered && o.continue_listening && !o.capture.wake_model.is_empty() && pending.is_none();
                    if follow {
                        control.send_replace(Control::Disabled);
                    }
                    let played = speech::reply(o, &msg, answer).await;
                    if follow {
                        if played {
                            followups(o, c, audio, session, control, pending).await;
                        }
                        control.send_replace(Control::Listen);
                    }
                }
            }
            Ok(Err("No speech detected.")) if status() != "Listening…" => {}
            Ok(Err(reason)) => {
                feedback(reason);
                // A wake during loading or silence must not announce a session or microphone error.
                if speak && speech::spoken_error(reason) {
                    speech::say(o, reason).await;
                }
            }
            Err(_) => feedback("Voice request timed out"),
        }
        // Never replay a second utterance which arrived while a slow action was in flight.
        while audio.try_recv().is_ok() {}
        if prompt && o.assistant && !o.capture.wake_model.is_empty() {
            control.send_replace(Control::Push);
        }
    }
}

pub fn shortcut(phrase: &str, confirm: bool) -> ExitCode {
    let result = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .map_err(|_| "Cannot start shortcut.")
        .and_then(|runtime| {
            runtime.block_on(async {
                let o = load()?;
                tokio::time::timeout(Duration::from_secs(25), commands::shortcut(&o, &Config::load(), phrase, confirm))
                    .await
                    .map_err(|_| "Shortcut timed out.")?
            })
        });
    match result {
        Ok(msg) => {
            println!("{msg}");
            ExitCode::SUCCESS
        }
        Err(e) => {
            eprintln!("{e}");
            ExitCode::FAILURE
        }
    }
}
