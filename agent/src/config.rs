//! The agent's settings: the same `client-service.json` the Qt desktop app reads and writes, with the
//! same keys and locations, so an existing install keeps working.
//!
//! Location: `$VRCX_CLIENT_CONFIG` if set. Otherwise the per-user file if it exists
//! (`%APPDATA%\VRCX\client-service.json`, `$XDG_CONFIG_HOME/vrcx/client-service.json`), else the shared
//! one (`%ProgramData%\VRCX\client-service.json`). Saving falls back to the per-user file when the
//! shared one cannot be written.

use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Config {
    /// The server's http(s) base, e.g. `http://server:5280`; the socket is `/1/ws`.
    pub server_address: String,
    /// The server's API token (`VRCX:Auth:Token`).
    pub bearer_token: String,
    /// Keeps this PC's log stream apart from other PCs'; the machine name when unset.
    pub client_id: String,
    /// Which running account owns the PC's shared outputs when several clients play.
    #[serde(skip_serializing_if = "String::is_empty")]
    pub preferred_game_account: String,
    /// Also show desktop toasts from other accounts actively playing on this PC.
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub secondary_game_toasts: bool,
    /// The VRChat log folder; empty means the platform default.
    pub vrchat_log_dir: String,
    /// Extra arguments VRChat is started with.
    pub launch_arguments: String,
    /// The VRChat folder or its launch.exe; empty means find it.
    pub vrc_launch_path_override: String,
    /// Where the web client is, for `vrcx://` commands; empty means the server address, which is
    /// right when the web image serves both (its Caddyfile proxies `/1/*` to the server).
    #[serde(skip_serializing_if = "String::is_empty")]
    pub web_address: String,
    /// Keeps this agent off its server's updates (`update.rs`). Written only when set, so the Qt
    /// app's file stays as it was.
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub disable_auto_update: bool,
    /// Draws the VR overlays through OpenXR where SteamVR is not running (`vr/xr`, Linux only). Off
    /// unless asked for: the OpenXR extension it needs is provisional.
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub openxr_overlay: bool,
    /// The user's own game log lines (`custom_logs.rs`), kept as they were written: a mistake in a
    /// rule must not make the whole file unreadable, and `setup` writes it back unchanged.
    #[serde(skip_serializing_if = "serde_json::Value::is_null")]
    pub custom_logs: serde_json::Value,
}

fn env(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|v| !v.is_empty())
}

fn home() -> PathBuf {
    env("USERPROFILE").or_else(|| env("HOME")).map(PathBuf::from).unwrap_or_default()
}

fn shared_path() -> PathBuf {
    if let Some(path) = env("VRCX_CLIENT_CONFIG") {
        return path.into();
    }
    if cfg!(windows) {
        PathBuf::from(env("ProgramData").unwrap_or_else(|| "C:/ProgramData".into())).join("VRCX/client-service.json")
    } else {
        user_path()
    }
}

fn user_path() -> PathBuf {
    if cfg!(windows) {
        env("APPDATA")
            .map(PathBuf::from)
            .unwrap_or_else(|| home().join("AppData/Roaming"))
            .join("VRCX/client-service.json")
    } else {
        env("XDG_CONFIG_HOME")
            .map(PathBuf::from)
            .unwrap_or_else(|| home().join(".config"))
            .join("vrcx/client-service.json")
    }
}

/// The file `load` reads.
pub fn path() -> PathBuf {
    let user = user_path();
    if env("VRCX_CLIENT_CONFIG").is_none() && user.exists() { user } else { shared_path() }
}

fn machine_name() -> String {
    env("COMPUTERNAME")
        .or_else(|| env("HOSTNAME"))
        .or_else(|| {
            std::fs::read_to_string("/etc/hostname").ok().map(|s| s.trim().to_owned()).filter(|s| !s.is_empty())
        })
        .unwrap_or_else(|| "client".into())
}

impl Config {
    pub fn load() -> Self {
        Self::load_from(&path())
    }

    pub fn load_from(path: &Path) -> Self {
        let mut config: Config = load_json(path).unwrap_or_default();
        if config.client_id.trim().is_empty() {
            config.client_id = machine_name();
        }
        config
    }

    /// Writes the settings, trimmed; returns where they went.
    pub fn save(&self) -> std::io::Result<PathBuf> {
        let mut clean = self.clone();
        for field in [
            &mut clean.server_address,
            &mut clean.client_id,
            &mut clean.vrchat_log_dir,
            &mut clean.launch_arguments,
            &mut clean.vrc_launch_path_override,
            &mut clean.web_address,
        ] {
            *field = field.trim().to_owned();
        }
        if env("VRCX_CLIENT_CONFIG").is_some() {
            return save_json_atomic(&shared_path(), &clean).map(|()| shared_path());
        }
        let user = user_path();
        let primary = if user.exists() { user.clone() } else { shared_path() };
        match save_json_atomic(&primary, &clean) {
            Ok(()) => Ok(primary),
            Err(_) if primary != user => save_json_atomic(&user, &clean).map(|()| user),
            Err(e) => Err(e),
        }
    }

    pub fn is_configured(&self) -> bool {
        !self.server_address.trim().is_empty()
    }

    /// `vrchat_log_dir` if set, else `%LocalAppData%Low\VRChat\VRChat` (where the original's
    /// GetVRChatAppDataLocation looks); on Linux VRChat's Proton prefix, in whichever Steam library
    /// holds it, of the Steam `steam_install_dir` finds and then of `$XDG_DATA_HOME/Steam`.
    pub fn log_dir(&self) -> Option<PathBuf> {
        if !self.vrchat_log_dir.trim().is_empty() {
            return Some(self.vrchat_log_dir.trim().into());
        }
        if cfg!(windows) {
            env("LOCALAPPDATA").map(|local| PathBuf::from(format!("{local}Low")).join("VRChat/VRChat"))
        } else {
            let data = env("XDG_DATA_HOME").map(PathBuf::from).unwrap_or_else(|| home().join(".local/share"));
            let roots: Vec<_> =
                crate::platform::steam_install_dir().into_iter().chain(std::iter::once(data.join("Steam"))).collect();
            proton_log_dir(&roots)
        }
    }

    /// The web client's base, without a trailing slash.
    pub fn web_base(&self) -> String {
        let web = if self.web_address.trim().is_empty() { &self.server_address } else { &self.web_address };
        web.trim().trim_end_matches('/').to_owned()
    }
}

/// VRChat's log folder inside its Proton prefix, looked for under each of the given Steam folders:
/// a folder's own `steamapps` first, which is where it was always looked for, then every library
/// its `libraryfolders.vdf` lists, as the registry and screenshot lookups search them
/// (`game::wine_prefixes`). VRChat installed to a second library has its prefix there.
pub fn proton_log_dir(steam_roots: &[PathBuf]) -> Option<PathBuf> {
    let libraries = steam_roots
        .iter()
        .flat_map(|steam| std::iter::once(steam.join("steamapps")).chain(crate::launcher::steam_libraries(steam)));
    libraries
        .map(|library| {
            crate::game::proton_prefix(&library).join("drive_c/users/steamuser/AppData/LocalLow/VRChat/VRChat")
        })
        .find(|dir| dir.exists())
}

/// A JSON file's value, or `None` when the file is missing or does not parse.
pub fn load_json<T: serde::de::DeserializeOwned>(path: &Path) -> Option<T> {
    serde_json::from_slice(&std::fs::read(path).ok()?).ok()
}

/// Writes a value as a JSON file in one step. The agent's files are read on other threads and by
/// `vrcxd-agent status` while they are written, and a reader that met a half-written file would take
/// it for a missing one and fall back to defaults.
pub fn save_json_atomic<T: Serialize>(path: &Path, value: &T) -> std::io::Result<()> {
    write_atomic(path, &serde_json::to_vec_pretty(value)?, "json.tmp")
}

/// Writes a file through a temporary one beside it, `path` with the extension `temp_extension`,
/// so that a reader never meets it half-written. The temporary file is removed when it cannot
/// take the file's place.
pub fn write_atomic(path: &Path, bytes: &[u8], temp_extension: &str) -> std::io::Result<()> {
    if let Some(dir) = path.parent() {
        std::fs::create_dir_all(dir)?;
    }
    let tmp = path.with_extension(temp_extension);
    std::fs::write(&tmp, bytes)?;
    std::fs::rename(&tmp, path).inspect_err(|_| {
        let _ = std::fs::remove_file(&tmp);
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_the_desktop_apps_keys() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("client-service.json");
        std::fs::write(
            &file,
            r#"{"serverAddress":"http://server:5280","bearerToken":"t","clientId":"pc","vrchatLogDir":"D:/logs","launchArguments":"--fps=144","vrcLaunchPathOverride":"","unknown":1}"#,
        )
        .unwrap();
        let config = Config::load_from(&file);
        assert_eq!(config.server_address, "http://server:5280");
        assert_eq!(config.bearer_token, "t");
        assert_eq!(config.client_id, "pc");
        assert_eq!(config.log_dir(), Some(PathBuf::from("D:/logs")));
        assert_eq!(config.launch_arguments, "--fps=144");
        assert_eq!(config.web_base(), "http://server:5280");
    }

    /// A Steam folder whose `libraryfolders.vdf` lists itself and then `extra`, as Steam writes it.
    fn steam_with_libraries(steam: &Path, extra: &[&Path]) {
        let entries: String = std::iter::once(steam)
            .chain(extra.iter().copied())
            .enumerate()
            .map(|(i, library)| {
                std::fs::create_dir_all(library.join("steamapps")).unwrap();
                let escaped = library.display().to_string().replace('\\', "\\\\");
                format!("\t\"{i}\"\n\t{{\n\t\t\"path\"\t\t\"{escaped}\"\n\t}}\n")
            })
            .collect();
        std::fs::create_dir_all(steam.join("config")).unwrap();
        let vdf = format!("\"libraryfolders\"\n{{\n{entries}}}\n");
        std::fs::write(steam.join("config/libraryfolders.vdf"), vdf).unwrap();
    }

    /// Makes VRChat's log folder in a library's Proton prefix and returns it.
    fn proton_logs(library: &Path) -> PathBuf {
        let logs =
            library.join("steamapps/compatdata/438100/pfx/drive_c/users/steamuser/AppData/LocalLow/VRChat/VRChat");
        std::fs::create_dir_all(&logs).unwrap();
        logs
    }

    // VRChat installed to another Steam library was looked for under Steam's own folder only.
    #[test]
    fn upstream_1076_the_log_folder_is_found_in_a_second_steam_library() {
        let dir = tempfile::tempdir().unwrap();
        let (steam, second) = (dir.path().join("Steam"), dir.path().join("games"));
        steam_with_libraries(&steam, &[&second]);
        assert_eq!(proton_log_dir(std::slice::from_ref(&steam)), None);
        let logs = proton_logs(&second);
        assert_eq!(proton_log_dir(&[steam]), Some(logs));
    }

    #[test]
    fn the_main_librarys_log_folder_is_preferred() {
        let dir = tempfile::tempdir().unwrap();
        let (steam, second) = (dir.path().join("Steam"), dir.path().join("games"));
        steam_with_libraries(&steam, &[&second]);
        proton_logs(&second);
        let logs = proton_logs(&steam);
        assert_eq!(proton_log_dir(&[steam]), Some(logs));
    }

    #[test]
    fn the_main_librarys_log_folder_needs_no_library_list() {
        let dir = tempfile::tempdir().unwrap();
        let steam = dir.path().join("Steam");
        let logs = proton_logs(&steam);
        assert_eq!(proton_log_dir(&[dir.path().join("missing"), steam]), Some(logs));
    }

    #[test]
    fn a_set_log_folder_wins_over_any_steam_library() {
        let dir = tempfile::tempdir().unwrap();
        let steam = dir.path().join("Steam");
        steam_with_libraries(&steam, &[]);
        proton_logs(&steam);
        let config = Config { vrchat_log_dir: " /somewhere/else ".into(), ..Default::default() };
        assert_eq!(config.log_dir(), Some(PathBuf::from("/somewhere/else")));
    }

    // Debian's Steam lives in ~/.steam/debian-installation, and VRChat's files were looked for in
    // ~/.local/share/Steam, a folder that may exist without Steam in it.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_1113_debians_steam_is_found_beside_an_empty_local_share_folder() {
        use crate::platform::tests::in_child;
        let dir = tempfile::tempdir().unwrap();
        let data = dir.path().join(".local/share");
        let test = concat!(module_path!(), "::upstream_1113_debians_steam_is_found_beside_an_empty_local_share_folder");
        if !in_child(test, &[("HOME", dir.path().as_os_str()), ("XDG_DATA_HOME", data.as_os_str())]) {
            return;
        }
        let home = PathBuf::from(std::env::var_os("HOME").unwrap());
        let debian = home.join(".steam/debian-installation");
        steam_with_libraries(&debian, &[]);
        std::os::unix::fs::symlink(&debian, home.join(".steam/steam")).unwrap();
        proton_logs(&debian);
        std::fs::create_dir_all(home.join(".local/share/Steam")).unwrap();

        let found = Config::default().log_dir().expect("VRChat's log folder");
        assert!(found.ends_with("LocalLow/VRChat/VRChat"), "{}", found.display());
    }

    #[test]
    fn a_missing_file_still_gets_a_client_id() {
        let config = Config::load_from(Path::new("does/not/exist.json"));
        assert!(!config.client_id.is_empty());
        assert!(!config.is_configured());
    }

    #[test]
    fn a_reader_never_sees_a_half_written_file() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("agent-settings.json");
        let short = Config::default();
        let long = Config { launch_arguments: "x".repeat(256 * 1024), ..Default::default() };
        save_json_atomic(&file, &long).unwrap();

        let done = std::sync::atomic::AtomicBool::new(false);
        std::thread::scope(|scope| {
            let reader = scope.spawn(|| {
                let mut reads = 0;
                while !done.load(std::sync::atomic::Ordering::Relaxed) {
                    let read: Config = load_json(&file).expect("a whole file on every read");
                    assert!(read == long || read == short);
                    reads += 1;
                }
                reads
            });
            for round in 0..200 {
                save_json_atomic(&file, if round % 2 == 0 { &short } else { &long }).unwrap();
            }
            done.store(true, std::sync::atomic::Ordering::Relaxed);
            assert!(reader.join().unwrap() > 0);
        });
        assert!(!file.with_extension("json.tmp").exists());
    }

    // The chosen update behaviour was back at its default after a restart.
    #[test]
    fn upstream_1255_auto_update_is_on_unless_turned_off_and_only_off_is_written() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("client-service.json");
        std::fs::write(&file, r#"{"serverAddress":"http://server:5280"}"#).unwrap();
        assert!(!Config::load_from(&file).disable_auto_update);

        save_json_atomic(&file, &Config::default()).unwrap();
        assert!(!std::fs::read_to_string(&file).unwrap().contains("disableAutoUpdate"));
        save_json_atomic(&file, &Config { disable_auto_update: true, ..Default::default() }).unwrap();
        assert!(std::fs::read_to_string(&file).unwrap().contains("disableAutoUpdate"));
        assert!(Config::load_from(&file).disable_auto_update);
    }

    #[test]
    fn upstream_1545_the_openxr_overlay_is_off_until_asked_for_and_only_on_is_written() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("client-service.json");
        save_json_atomic(&file, &Config::default()).unwrap();
        assert!(!std::fs::read_to_string(&file).unwrap().contains("openxrOverlay"));
        assert!(!Config::load_from(&file).openxr_overlay);
        std::fs::write(&file, r#"{"openxrOverlay":true}"#).unwrap();
        assert!(Config::load_from(&file).openxr_overlay);
    }

    #[test]
    fn upstream_1989_shared_outputs_and_secondary_toasts_are_opt_in() {
        let defaults = serde_json::to_value(Config::default()).unwrap();
        assert!(defaults.get("preferredGameAccount").is_none());
        assert!(defaults.get("secondaryGameToasts").is_none());
        let config: Config =
            serde_json::from_str(r#"{"preferredGameAccount":"usr_second","secondaryGameToasts":true}"#).unwrap();
        assert_eq!(config.preferred_game_account, "usr_second");
        assert!(config.secondary_game_toasts);
    }

    #[test]
    fn a_wrong_custom_log_rule_leaves_the_other_settings_and_is_written_back() {
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("client-service.json");
        std::fs::write(&file, r#"{"serverAddress":"http://server:5280","customLogs":[{"wrong":1}]}"#).unwrap();
        let config = Config::load_from(&file);
        assert_eq!(config.server_address, "http://server:5280");
        save_json_atomic(&file, &config).unwrap();
        assert_eq!(Config::load_from(&file), config);
        assert_eq!(config.custom_logs, serde_json::json!([{ "wrong": 1 }]));

        save_json_atomic(&file, &Config::default()).unwrap();
        assert!(!std::fs::read_to_string(&file).unwrap().contains("customLogs"));
    }

    #[test]
    fn the_web_address_wins_when_set() {
        let config = Config {
            server_address: "http://server:5280/".into(),
            web_address: "https://vrcx.example/".into(),
            ..Default::default()
        };
        assert_eq!(config.web_base(), "https://vrcx.example");
    }

    // On Linux VRChat's files were looked for without Steam's compatdata folder in the path, so
    // there was no game log.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_789_vrchats_logs_are_found_in_steams_compatdata() {
        use crate::platform::tests::in_child;
        let dir = tempfile::tempdir().unwrap();
        let data = dir.path().join(".local/share");
        let test = concat!(module_path!(), "::upstream_789_vrchats_logs_are_found_in_steams_compatdata");
        if !in_child(test, &[("HOME", dir.path().as_os_str()), ("XDG_DATA_HOME", data.as_os_str())]) {
            return;
        }
        let steam = PathBuf::from(std::env::var_os("XDG_DATA_HOME").unwrap()).join("Steam");
        assert_eq!(Config::default().log_dir(), None);
        let logs = proton_logs(&steam);

        assert_eq!(Config::default().log_dir(), Some(logs));
    }

    // The same install script looked for the Flatpak Steam's VRChat too.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_789_a_flatpak_steams_vrchat_logs_are_found() {
        use crate::platform::tests::in_child;
        let dir = tempfile::tempdir().unwrap();
        let data = dir.path().join(".local/share");
        let test = concat!(module_path!(), "::upstream_789_a_flatpak_steams_vrchat_logs_are_found");
        if !in_child(test, &[("HOME", dir.path().as_os_str()), ("XDG_DATA_HOME", data.as_os_str())]) {
            return;
        }
        let home = PathBuf::from(std::env::var_os("HOME").unwrap());
        let flatpak = home.join(".var/app/com.valvesoftware.Steam/.local/share/Steam");
        // What makes a folder Steam's, to the original: its library list.
        steam_with_libraries(&flatpak, &[]);
        let logs = proton_logs(&flatpak);

        assert_eq!(Config::default().log_dir(), Some(logs));
    }

    // The original's order: the native Steam, the Flatpak one, then ~/.steam/steam, and only a
    // folder with a library list counts.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_789_1113_steam_is_looked_for_in_the_originals_order() {
        use crate::platform::steam_install_dir;
        use crate::platform::tests::in_child;
        let dir = tempfile::tempdir().unwrap();
        let test = concat!(module_path!(), "::upstream_789_1113_steam_is_looked_for_in_the_originals_order");
        if !in_child(test, &[("HOME", dir.path().as_os_str())]) {
            return;
        }
        let home = PathBuf::from(std::env::var_os("HOME").unwrap());
        let native = home.join(".local/share/Steam");
        let flatpak = home.join(".var/app/com.valvesoftware.Steam/.local/share/Steam");
        let linked = home.join(".steam/steam");
        assert_eq!(steam_install_dir(), None);
        // With no list anywhere, a folder that is there.
        std::fs::create_dir_all(&linked).unwrap();
        assert_eq!(steam_install_dir(), Some(linked.clone()));
        for steam in [&linked, &flatpak, &native] {
            steam_with_libraries(steam, &[]);
            assert_eq!(steam_install_dir().as_ref(), Some(steam));
        }
    }
}
