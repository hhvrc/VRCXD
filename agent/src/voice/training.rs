//! Local, interactive training. A rehearsal has no path to command execution.
use super::{
    Options,
    capture::{self, CaptureConfig},
    disabled, load,
};
use crate::{
    config::Config,
    platform,
    update::{Auth, request},
};
use base64::Engine as _;
use serde::{Deserialize, Serialize};
use std::{
    io::{self, IsTerminal, Write},
    path::{Path, PathBuf},
    process::ExitCode,
    time::Duration,
};

type Result<T> = std::result::Result<T, &'static str>;

#[derive(Serialize, Deserialize)]
struct Correction {
    account: String,
    heard: String,
    target: String,
    destination: String,
}

#[derive(Default, Serialize, Deserialize)]
pub(super) struct Training {
    calibration: Option<CaptureConfig>,
    corrections: Vec<Correction>,
}

pub(super) fn file() -> PathBuf {
    platform::data_dir().join("voice-training.json")
}

fn remove_if_present(path: &Path) -> Result<()> {
    match std::fs::remove_file(path) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(()),
        Err(_) => Err("Cannot remove training file."),
    }
}

pub(super) fn clear_calibration() -> Result<()> {
    let mut current = Training::read(&file())?;
    current.calibration = None;
    current.save(&file())
}

impl Training {
    pub(super) fn ignore_local_phrases(&mut self) {
        self.corrections.clear();
    }

    pub(super) fn has_calibration(&self) -> bool {
        self.calibration.is_some()
    }

    pub(super) fn read(path: &Path) -> Result<Self> {
        match std::fs::read(path) {
            Ok(data) => serde_json::from_slice(&data)
                .map_err(|_| "Invalid voice-training.json. Reset training or repair the file."),
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(Self::default()),
            Err(_) => Err("Cannot read voice-training.json."),
        }
    }

    fn save(&self, path: &Path) -> Result<()> {
        // Only the agent lock holder writes this file. Never reuse a temporary file with unknown permissions.
        let tmp = path.with_extension("json.new");
        // A crash between sync and rename can strand an unfinished write.
        remove_if_present(&tmp)?;
        let mut opts = std::fs::OpenOptions::new();
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            opts.mode(0o600);
        }
        let mut out =
            opts.write(true).create_new(true).open(&tmp).map_err(|_| "Cannot create voice-training.json.new.")?;
        let result =
            serde_json::to_writer_pretty(&mut out, self).map_err(io::Error::other).and_then(|_| out.sync_all());
        drop(out);
        result.and_then(|_| std::fs::rename(&tmp, path)).map_err(|_| {
            let _ = std::fs::remove_file(tmp);
            "Cannot save training."
        })
    }

    pub(super) fn apply(&self, options: &mut Options) -> Vec<bool> {
        let mic = &mut options.capture;
        if let Some(saved) = &self.calibration
            && saved.microphone == mic.microphone
            && saved.wake_model == mic.wake_model
        {
            mic.noise_floor = saved.noise_floor;
            mic.silence_ms = saved.silence_ms;
            if !mic.wake_model.is_empty() {
                mic.threshold = saved.threshold;
            }
        }
        // Explicit aliases and newly configured commands take priority over old training.
        self.corrections
            .iter()
            .map(|c| {
                options
                    .accounts
                    .get_mut(&c.account)
                    .is_some_and(|profile| profile.learn(&c.heard, &c.target, &c.destination).is_ok())
            })
            .collect()
    }
}

fn ask(prompt: &str) -> Result<String> {
    print!("{prompt} ");
    io::stdout().flush().map_err(|_| "Console unavailable.")?;
    let mut s = String::new();
    if io::stdin().read_line(&mut s).map_err(|_| "Cannot read answer.")? == 0 {
        return Err("Input closed.");
    }
    Ok(s.trim().to_string())
}

fn confirm(prompt: &str) -> Result<bool> {
    let confirmed = ask(prompt)?.eq_ignore_ascii_case("yes");
    if !confirmed {
        println!("Cancelled. Nothing changed.");
    }
    Ok(confirmed)
}

fn pick(items: &[String]) -> Result<usize> {
    for (i, item) in items.iter().enumerate() {
        println!("  {}) {item}", i + 1);
    }
    ask("Choose a number or Enter to cancel.")?
        .parse::<usize>()
        .ok()
        .and_then(|n| n.checked_sub(1))
        .filter(|i| *i < items.len())
        .ok_or("Cancelled.")
}

fn record(config: &CaptureConfig, prompt: &str, seconds: u32) -> Result<Vec<i16>> {
    println!("{prompt} ({seconds} seconds)");
    if !ask("Press Enter to record or type anything to cancel.")?.is_empty() {
        return Err("Cancelled.");
    }
    println!("Recording now…");
    let samples = capture::sample(config, seconds)?;
    println!("Microphone closed.");
    Ok(samples)
}

fn calibrate(config: &CaptureConfig, training: &mut Training) -> Result<()> {
    println!("These samples stay in memory on this PC. Nothing is sent to the speech service.");
    let quiet = record(config, "Stay quiet with your usual background noise.", 3)?;
    let samples = |prompt: &str| -> Result<Vec<Vec<i16>>> {
        (1..=3)
            .map(|i| {
                println!("Sample {i} of 3");
                record(config, prompt, 4)
            })
            .collect()
    };
    let speech = samples("Say a typical command at your normal pace without the wake word.")?;
    // The gap after a wake word includes the chime and should never lengthen normal commands.
    let manual = CaptureConfig { wake_model: String::new(), ..config.clone() };
    let mut result = capture::calibrate(&manual, &quiet, &speech, &[])?;
    if config.wake_model.starts_with("speech:") {
        result.wake_model.clone_from(&config.wake_model);
        result.threshold = config.threshold;
    } else if !config.wake_model.is_empty() {
        let wake = samples("Say only your wake word once.")?;
        result.threshold = capture::calibrate(config, &quiet, &wake, &speech)?.threshold;
        result.wake_model.clone_from(&config.wake_model);
    }
    println!("Noise floor {:.1}, end-of-speech pause {} ms.", result.noise_floor, result.silence_ms);
    if !result.wake_model.is_empty() {
        println!("Wake threshold {:.3}", result.threshold);
    }
    if confirm("Type yes to use these settings instead of the manual values.")? {
        training.calibration = Some(result);
        training.save(&file())?;
        println!("Calibration saved.");
    }
    Ok(())
}

pub(super) const RECOGNITION_UNAVAILABLE: &str = "Speech recognition is unavailable. Please try again.";
pub(super) const RECOGNITION_TIMEOUT: &str = "Speech recognition timed out. Please try again.";

pub(super) fn rehearsal_error(error: &str) -> &'static str {
    match crate::update::response_status(error) {
        Some(401 | 403) => "The voice worker rejected the token. Check the voice token.",
        Some(404) => "The rehearsal endpoint was not found. Check the worker address and version.",
        Some(429) => "The voice worker is busy. Wait a moment and try again.",
        Some(408 | 504) => RECOGNITION_TIMEOUT,
        Some(503) => RECOGNITION_UNAVAILABLE,
        Some(_) => "Rehearsal failed. Check the voice worker and speech provider.",
        None if error == "the answer is too large" => "The voice worker response was too large.",
        None => "Cannot reach the voice worker. Check the address, connection and TLS certificate.",
    }
}

pub(super) async fn rehearse(o: &Options, samples: &[i16]) -> Result<String> {
    transcribe(o, samples).await?.ok_or("No speech recognized.")
}

pub(super) async fn transcribe(o: &Options, samples: &[i16]) -> Result<Option<String>> {
    #[derive(Deserialize)]
    #[serde(deny_unknown_fields)]
    struct Response {
        transcript: serde_json::Value,
    }
    let pcm: Vec<u8> = samples.iter().flat_map(|v| v.to_le_bytes()).collect();
    let body = serde_json::json!({
        "language": if o.language.is_empty() {"auto"} else {&o.language},
        "audio":base64::engine::general_purpose::STANDARD.encode(pcm)
    })
    .to_string();
    let bytes = tokio::time::timeout(
        Duration::from_secs(42),
        request(&o.worker, "v1/rehearse", Auth::Voice(&o.token), Some(&body), 8192),
    )
    .await
    .map_err(|_| RECOGNITION_TIMEOUT)?
    .map_err(|error| rehearsal_error(&error))?;
    let response: Response = serde_json::from_slice(&bytes).map_err(|_| "Invalid rehearsal response.")?;
    clean_transcript(response.transcript)
}

pub(super) fn clean_transcript(transcript: serde_json::Value) -> Result<Option<String>> {
    let text = match transcript {
        serde_json::Value::Null => return Ok(None),
        serde_json::Value::String(s) => s,
        _ => return Err("Invalid rehearsal response."),
    };
    if text.chars().any(|c| c.is_control() || matches!(c,'\u{202a}'..='\u{202e}'|'\u{2066}'..='\u{2069}')) {
        return Err("Invalid transcript.");
    }
    Ok(Some(text.trim().to_owned()))
}

fn teach(o: &mut Options, training: &mut Training, spoken: bool) -> Result<()> {
    let accounts: Vec<_> = o.accounts.keys().cloned().collect();
    println!("Which account should learn this phrase?");
    let account = accounts[pick(&accounts)?].clone();
    let runtime =
        tokio::runtime::Builder::new_current_thread().enable_all().build().map_err(|_| "Cannot start training.")?;
    let config = Config::load();
    let remote = if o.server_profiles {
        let r = runtime.block_on(super::commands::remote::Remote::get(&config, &account))?;
        o.accounts.insert(account.clone(), r.profile.clone());
        Some(r)
    } else {
        None
    };
    let targets = o.accounts[&account].teachable();
    println!("Which command do you mean?");
    let index = pick(&targets.iter().map(|t| t.0.clone()).collect::<Vec<_>>())?;
    let (target, destination) = targets[index].clone();
    let heard = if spoken {
        if o.token.trim() == Config::load().bearer_token.trim() {
            return Err("Use a separate voice worker token.");
        }
        println!("One practice clip will go to {}. Its speech provider may be hosted. No command will run.", o.worker);
        if !confirm("Type yes to send the next recording for transcription.")? {
            return Ok(());
        }
        let samples = record(&o.capture, &format!("Say the phrase you use for “{target}”, without a wake word."), 5)?;
        tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()
            .map_err(|_| "Cannot start rehearsal.")?
            .block_on(rehearse(o, &samples))?
    } else {
        ask("Type the phrase you want the recognizer to accept.")?
    };
    println!("Heard “{heard}”");
    o.accounts.get_mut(&account).ok_or("Missing account.")?.learn(&heard, &target, &destination)?;
    println!("For {account}, “{heard}” will mean “{target}”.");
    if let Some(mut r) = remote {
        if confirm("Type yes to save this phrase to your VRCXD account. Remove it in the Commands editor.")? {
            r.profile = o.accounts[&account].clone();
            runtime.block_on(r.save(&config, &account))?;
            println!("Phrase saved.");
        }
    } else if confirm("Type yes to save this correction on this PC.")? {
        training.corrections.push(Correction { account, heard, target, destination });
        training.save(&file())?;
        println!("Correction saved.");
    }
    Ok(())
}

fn wizard() -> Result<()> {
    if !io::stdin().is_terminal() || !io::stdout().is_terminal() {
        return Err("Run voice-train in an interactive terminal.");
    }
    let _lock = crate::instance_lock()
        .map_err(|_| "Quit the running agent before training so practice cannot trigger live commands.")?;
    println!("Voice training • Nothing here runs a VRChat command.");
    loop {
        println!(
            "\n1  Calibrate microphone and wake word\n2  Practice a command\n3  Teach a typed phrase\n4  Review or remove corrections\n5  Clear calibration\n6  Reset all training"
        );
        let choice = ask("Choose 1–6 or press Enter to finish.")?;
        if choice.is_empty() {
            return Ok(());
        }
        if choice == "6" {
            if confirm("Type yes to delete all local calibration and learned phrases for every account.")? {
                remove_if_present(&file().with_extension("json.new"))?;
                match std::fs::remove_file(file()) {
                    Ok(()) => println!("Training cleared."),
                    Err(e) if e.kind() == io::ErrorKind::NotFound => println!("No training saved."),
                    Err(_) => return Err("Could not clear training."),
                }
            }
            continue;
        }
        let mut training = Training::read(&file())?;
        let result = match choice.as_str() {
            "4" if training.corrections.is_empty() => Err("No corrections saved."),
            "4" => {
                let active = load().map(|mut o| training.apply(&mut o)).unwrap_or_default();
                let items = training
                    .corrections
                    .iter()
                    .enumerate()
                    .map(|(i, c)| {
                        let state = if active.get(i) == Some(&true) { "" } else { "[inactive] " };
                        format!("{state}{} • {} → {}", c.account, c.heard, c.target)
                    })
                    .collect::<Vec<_>>();
                if let Ok(i) = pick(&items)
                    && confirm("Type yes to remove this phrase.")?
                {
                    training.corrections.remove(i);
                    training.save(&file())?;
                }
                Ok(())
            }
            "5" => {
                if confirm("Type yes to return to manual microphone settings.")? {
                    training.calibration = None;
                    training.save(&file())?;
                }
                Ok(())
            }
            "1" | "2" | "3" => {
                let mut o = load()?;
                if choice != "3" && (!o.enabled || disabled().exists()) {
                    println!(
                        "Enable voice in voice.json, start the agent, unmute in the tray, then quit the agent before training."
                    );
                    continue;
                }
                if choice == "1" {
                    calibrate(&o.capture, &mut training)
                } else {
                    training.apply(&mut o);
                    teach(&mut o, &mut training, choice == "2")
                }
            }
            _ => Err("Unknown option."),
        };
        if let Err(reason) = result {
            println!("{reason}");
        }
    }
}

pub(crate) fn run() -> ExitCode {
    match wizard() {
        Ok(()) => {
            println!("Start the agent to use your settings.");
            ExitCode::SUCCESS
        }
        Err(e) => {
            eprintln!("{e}");
            ExitCode::FAILURE
        }
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn rehearsal_reports_actionable_failures_without_echoing_request_data() {
        for (error, hint) in [
            ("/private answered 401", "token"),
            ("/private answered 403", "token"),
            ("/private answered 404", "version"),
            ("/private answered 429", "busy"),
            ("/private answered 503", "unavailable"),
            ("/private answered 504", "timed out"),
            ("/private answered 500", "provider"),
            ("the answer is too large", "too large"),
            ("private certificate error", "TLS"),
        ] {
            let message = super::rehearsal_error(error);
            assert_eq!(super::super::speech::spoken_error(message), matches!(hint, "unavailable" | "timed out"));
            assert!(message.contains(hint) && !message.contains("private"));
        }
    }

    use super::*;

    fn example() -> Options {
        serde_json::from_str(include_str!("example.json")).unwrap()
    }

    fn correction() -> Correction {
        Correction {
            account: example().accounts.into_keys().next().unwrap(),
            heard: "Wear Amber.".into(),
            target: "wear Ember".into(),
            destination: "avtr_00000000-0000-0000-0000-000000000001".into(),
        }
    }

    #[test]
    fn training_is_private_and_cannot_enable_voice_or_change_devices() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("voice-training.json");
        let mut training = Training::read(&path).unwrap();
        let mut o = example();
        training.calibration =
            Some(CaptureConfig { silence_ms: 950, noise_floor: 110.0, chime: false, ..o.capture.clone() });
        training.corrections.push(correction());
        std::fs::write(path.with_extension("json.new"), "interrupted").unwrap();
        training.save(&path).unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            assert_eq!(path.metadata().unwrap().permissions().mode() & 0o077, 0);
        }
        let stored = std::fs::read_to_string(&path).unwrap();
        for field in ["audio", "worker", "token", "enabled"] {
            assert!(!stored.contains(field));
        }
        let training = Training::read(&path).unwrap();
        training.apply(&mut o);
        assert_eq!(o.capture.silence_ms, 950);
        assert_eq!(o.capture.noise_floor, 110.0);
        assert!(o.capture.chime && !o.enabled);
        let mut other = example();
        other.capture.microphone = "headset".into();
        training.apply(&mut other);
        assert_eq!(other.capture.silence_ms, 800);
        Training::default().save(&path).unwrap();
        assert!(Training::read(&path).unwrap().corrections.is_empty());
    }

    #[test]
    fn corrections_are_scoped_to_the_account_and_original_avatar_and_never_shadow_commands() {
        let training = Training { corrections: vec![correction()], ..Default::default() };
        let mut o = example();
        let c = correction();
        let other = "usr_00000000-0000-0000-0000-000000000002";
        o.accounts.insert(other.into(), example().accounts.remove(&c.account).unwrap());
        assert_eq!(training.apply(&mut o), [true]);
        assert_eq!(training.apply(&mut o), [false]);
        let mut remote_training = Training { corrections: vec![correction()], ..Default::default() };
        remote_training.ignore_local_phrases();
        assert!(remote_training.apply(&mut o).is_empty());
        assert!(o.accounts.get_mut(&c.account).unwrap().learn(&c.heard, &c.target, &c.destination).is_err());
        let p = o.accounts.get_mut(other).unwrap();
        for bad in ["Wear Ember.", "who joined?", "confirm save", "   ", "😅", "load night-mode", "one\nline"] {
            assert!(p.learn(bad, &c.target, &c.destination).is_err(), "{bad}");
        }
        assert!(p.learn("ok please", "confirm save", "confirm").is_err());
        assert!(p.learn("put this on", &c.target, "another avatar").is_err());
        assert!(p.learn(&c.heard, &c.target, &c.destination).is_ok());
    }
}
