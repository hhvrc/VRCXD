//! The agent's own behaviour, set from the web client's settings (`apply_agent_settings`) and kept in
//! `agent-settings.json` next to its logs, so it holds while the browser is closed. Only this agent
//! writes the file, so it is read once and the settings in effect are kept in a watch channel that
//! the OpenVR thread sleeps on.

use std::path::Path;
use std::sync::LazyLock;

use serde::{Deserialize, Serialize};
use tokio::sync::watch;

use crate::config;
use crate::platform;
use crate::proto::AgentSettings;

#[derive(Debug, Default, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Settings {
    pub app_launcher_enabled: bool,
    pub app_launcher_kill_on_exit: bool,
    pub app_launcher_run_once: bool,
    pub relaunch_after_crash: bool,
    pub auto_sweep_cache: bool,
    pub ugc_folder: String,
    pub open_vr: bool,
    pub open_vr_always: bool,
    pub wrist_overlay: bool,
    pub overlay_menu_button: bool,
    pub overlay_hand: u32,
    /// The original's gameLogDisabled: the log is not read.
    pub game_log_disabled: bool,
}

fn path() -> std::path::PathBuf {
    platform::data_dir().join("agent-settings.json")
}

/// The settings in effect: the file as it was when first asked for, then each set the web client
/// sends.
static CURRENT: LazyLock<watch::Sender<Settings>> =
    LazyLock::new(|| watch::channel(config::load_json(&path()).unwrap_or_default()).0);

impl Settings {
    /// The settings in effect.
    pub fn current() -> Self {
        CURRENT.borrow().clone()
    }

    /// The settings in effect, told of each change.
    pub fn subscribe() -> watch::Receiver<Self> {
        CURRENT.subscribe()
    }

    /// Saves them and puts them in effect.
    pub fn apply(self) -> std::io::Result<()> {
        apply_to(&path(), &CURRENT, self)
    }
}

/// Saved first, so that settings that could not be kept are not in effect either.
fn apply_to(path: &Path, current: &watch::Sender<Settings>, settings: Settings) -> std::io::Result<()> {
    config::save_json_atomic(path, &settings)?;
    current.send_replace(settings);
    Ok(())
}

impl From<AgentSettings> for Settings {
    fn from(s: AgentSettings) -> Self {
        Self {
            app_launcher_enabled: s.app_launcher_enabled,
            app_launcher_kill_on_exit: s.app_launcher_kill_on_exit,
            app_launcher_run_once: s.app_launcher_run_once,
            relaunch_after_crash: s.relaunch_after_crash,
            auto_sweep_cache: s.auto_sweep_cache,
            ugc_folder: s.ugc_folder.trim().to_owned(),
            open_vr: s.open_vr,
            open_vr_always: s.open_vr_always,
            wrist_overlay: s.wrist_overlay,
            overlay_menu_button: s.overlay_menu_button,
            overlay_hand: s.overlay_hand,
            game_log_disabled: s.game_log_disabled,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn applied_settings_are_saved_and_in_effect() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("agent-settings.json");
        let (current, mut seen) = watch::channel(Settings::default());
        let on = Settings { open_vr: true, ugc_folder: "D:/ugc".into(), ..Settings::default() };
        apply_to(&file, &current, on.clone()).unwrap();
        assert!(seen.has_changed().unwrap());
        assert_eq!(*seen.borrow_and_update(), on);
        assert_eq!(config::load_json::<Settings>(&file), Some(on.clone()));

        // Settings that cannot be saved are not in effect.
        let blocked = dir.path().join("file");
        std::fs::write(&blocked, "").unwrap();
        assert!(apply_to(&blocked.join("agent-settings.json"), &current, Settings::default()).is_err());
        assert!(!seen.has_changed().unwrap());
        assert_eq!(*current.borrow(), on);
    }
}
