//! Starting and stopping VRChat: the original's `GameHandler.StartGame`, `StartGameFromPath`,
//! `QuitGame` and `VRCIPC` (handing an instance to the running game), as the Qt app ported them. On
//! Linux, where Steam runs VRChat under Proton, starting and handing over follow the original's
//! `Dotnet/AppApi/Electron/GameHandler.cs`.

use std::path::{Path, PathBuf};
use std::sync::LazyLock;
use std::time::Duration;

use regex::Regex;
use tokio::sync::watch;
use tracing::{info, warn};

use crate::actions::Answer;
use crate::config::Config;
use crate::platform;
use crate::proto::{ActionStatus, LaunchVrchat};

pub const VRCHAT_STEAM_APP_ID: &str = "438100";
pub const GAME_PROCESS: &str = "VRChat.exe";

/// The Wine prefix Proton makes for VRChat in a Steam library's `steamapps` folder.
pub fn proton_prefix(library: &Path) -> PathBuf {
    library.join("compatdata").join(VRCHAT_STEAM_APP_ID).join("pfx")
}

/// The Wine prefixes VRChat may run in under Proton, the likeliest first: the one the log folder
/// is in, then VRChat's compatdata in every Steam library.
pub fn wine_prefixes(config: &Config) -> Vec<PathBuf> {
    let from_logs = config.log_dir().and_then(|dir| {
        let drive_c = dir.ancestors().find(|a| a.file_name().is_some_and(|n| n == "drive_c"))?;
        Some(drive_c.parent()?.to_owned())
    });
    let steam = platform::steam_install_dir();
    let libraries = steam.iter().flat_map(|s| crate::launcher::steam_libraries(s));
    let from_steam = libraries.map(|l| proton_prefix(&l));
    from_logs.into_iter().chain(from_steam).collect()
}

/// A `vrchat://launch` link and nothing else. The server checks this too, but the agent is what
/// runs the process, so it does not take the server's word for it.
pub fn is_valid_launch_url(url: &str) -> bool {
    static PATTERN: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"^vrchat://launch\?ref=vrcx\.app&id=[A-Za-z0-9_:~().\-]+(&shortName=[A-Za-z0-9_\-]+)?$").unwrap()
    });
    PATTERN.is_match(url)
}

/// Splits launch arguments the way Qt's `QProcess::splitCommand` does: whitespace separates,
/// double quotes group, and three quotes in a row are one literal quote.
pub fn split_command(command: &str) -> Vec<String> {
    let mut args = Vec::new();
    let mut current = String::new();
    let mut quote_count = 0;
    let mut in_quote = false;
    for c in command.chars() {
        if c == '"' {
            quote_count += 1;
            if quote_count == 3 {
                quote_count = 0;
                current.push(c);
            }
            continue;
        }
        if quote_count > 0 {
            if quote_count == 1 {
                in_quote = !in_quote;
            }
            quote_count = 0;
        }
        if !in_quote && c.is_whitespace() {
            if !current.is_empty() {
                args.push(std::mem::take(&mut current));
            }
        } else {
            current.push(c);
        }
    }
    if !current.is_empty() {
        args.push(current);
    }
    args
}

/// launch.exe's arguments, in the original's order. `previous` is set for a relaunch after a
/// crash: what the crashed game was started with (`relaunch_arguments`), which then stands in
/// place of the PC's launch arguments and of the desktop mode asked for, as the original's
/// `launchGame(..., previousArguments)` has it. So the game comes back in the VRChat profile it
/// ran in (upstream #645) and in the mode it ran in. A crashed game that had no arguments at all
/// is started with the PC's own, as the original does, but without their `--profile`: it ran in
/// profile 0.
pub fn game_arguments(
    url: &str,
    launch_arguments: &str,
    desktop_mode: bool,
    previous: Option<&[String]>,
) -> Vec<String> {
    let mut args = Vec::new();
    if !url.is_empty() {
        args.push(url.to_owned());
    }
    let configured = split_command(launch_arguments);
    match previous {
        Some(previous) if !previous.is_empty() => {
            args.extend(previous.iter().cloned());
            return args;
        }
        Some(_) => args.extend(configured.into_iter().filter(|a| !is_profile_argument(a))),
        None => args.extend(configured),
    }
    if desktop_mode {
        args.push("--no-vr".into());
    }
    args
}

/// These arguments with the VRChat profile the web client asked for in place of any they name, as
/// the original's launch options edit `--profile` in the arguments it keeps (upstream PR #1986).
/// With none asked for they stay as they are, a `--profile` of the PC's own among them. It is a
/// number, so whatever the server sends can only ever pick a profile.
fn with_profile(mut args: Vec<String>, profile: Option<u32>) -> Vec<String> {
    if let Some(profile) = profile {
        args.retain(|a| !is_profile_argument(a));
        args.push(format!("--profile={profile}"));
    }
    args
}

/// The profile a launch starts in, when it names one. Never for a relaunch after a crash, whose
/// arguments already say the profile the game ran in.
fn chosen_profile(launch: &LaunchVrchat) -> Option<u32> {
    launch.profile.filter(|_| !launch.after_crash)
}

fn is_profile_argument(arg: &str) -> bool {
    arg == "--profile" || arg.starts_with("--profile=")
}

/// What of a game process's arguments (its executable first) a relaunch uses again, as the
/// original's `GetRelaunchArguments`: not the executable, the `vrchat://` link or the startup
/// timestamp the launcher adds.
pub fn relaunch_arguments(args: &[String]) -> Vec<String> {
    args.iter()
        .skip(1)
        .filter(|a| !a.to_ascii_lowercase().contains("vrchat://") && !a.starts_with("--startup-begin-ts="))
        .cloned()
        .collect()
}

/// Whether these arguments start VRChat in desktop mode.
pub fn has_no_vr(args: &[String]) -> bool {
    args.iter().any(|a| a == "--no-vr")
}

/// The arguments as one line for the web client's launch options (the original's
/// `GetVRChatLaunchArguments` string), one with a space in it quoted.
pub fn arguments_line(args: &[String]) -> String {
    let quoted = |a: &String| {
        if a.is_empty() || a.contains(char::is_whitespace) { format!("\"{a}\"") } else { a.clone() }
    };
    args.iter().map(quoted).collect::<Vec<_>>().join(" ")
}

/// What the agent knows of what the game was started with (the original's `VrcLaunchArguments`):
/// read from the process when it is first seen, and handed on once it exits, so a second VRChat
/// (`--allowMultiple`) seen afterwards does not replace the crashed one's. The game's command
/// line, not its log: worlds can write into the log, only whoever starts the process sets its
/// arguments (upstream PR #1953). They stay on this PC for the relaunch: the server is told them
/// for display and never sends any but a profile's number (`LaunchVrchat` in the proto).
#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub struct GameArguments {
    /// The running game's process and `relaunch_arguments` of it (`None` when its arguments could
    /// not be read).
    running: Option<(u32, Option<Vec<String>>)>,
    /// Those of the game that exited last; `None` when not known.
    exited: Option<Vec<String>>,
    /// More than one VRChat runs, so the watched one does not speak for the PC's mode.
    several: bool,
}

impl GameArguments {
    /// The game process now watched (`None`: no game runs), and a way to read a process's arguments.
    pub fn observe(&mut self, pid: Option<u32>, arguments: impl FnOnce(u32) -> Option<Vec<String>>) {
        if self.running.as_ref().map(|(p, _)| *p) == pid {
            return;
        }
        if let Some((_, previous)) = self.running.take() {
            self.exited = previous;
        }
        self.running = pid.map(|pid| (pid, arguments(pid).map(|args| relaunch_arguments(&args))));
    }

    /// Which of the running games to watch: the one watched already while it runs, whatever order
    /// the system lists them in, or a second client (upstream #1989) would look like the first
    /// one's exit.
    fn choose(&mut self, games: &[u32]) -> Option<u32> {
        self.several = games.len() > 1;
        let watched = self.running.as_ref().map(|(pid, _)| *pid).filter(|pid| games.contains(pid));
        watched.or_else(|| games.first().copied())
    }

    /// What a relaunch after a crash starts the game with.
    pub fn after_crash(&self) -> Option<Vec<String>> {
        self.exited.clone()
    }

    /// What the running game, or else the one that ran last, was started with.
    pub fn last(&self) -> Option<&[String]> {
        match &self.running {
            Some((_, args)) => args.as_deref(),
            None => self.exited.as_deref(),
        }
    }

    /// The running game was started with `--no-vr`. The original's `OnProcessStateChanged` adds a
    /// desktop-mode log entry for it, for when VRCX starts after the log's "VR Disabled" line.
    /// Not said of several games: one of them may be in VR, and their logs tell.
    pub fn running_no_vr(&self) -> bool {
        !self.several && matches!(&self.running, Some((_, Some(args))) if has_no_vr(args))
    }
}

static GAME_ARGUMENTS: std::sync::Mutex<GameArguments> =
    std::sync::Mutex::new(GameArguments { running: None, exited: None, several: false });

fn game_arguments_seen() -> std::sync::MutexGuard<'static, GameArguments> {
    GAME_ARGUMENTS.lock().unwrap_or_else(std::sync::PoisonError::into_inner)
}

/// What the server is told of how the game was started.
#[derive(Debug, Default, Clone, PartialEq, Eq)]
pub struct LaunchReport {
    /// `arguments_line` of the running or last game; empty when not known.
    pub arguments: String,
    /// The running game was started with `--no-vr`.
    pub no_vr: bool,
}

pub fn launch_report() -> LaunchReport {
    let seen = game_arguments_seen();
    LaunchReport { arguments: seen.last().map(arguments_line).unwrap_or_default(), no_vr: seen.running_no_vr() }
}

/// Whether the path is on another machine (`\\host\share`), as the original's `IsNetworkPath`: the full
/// path starts with two separators, and a path that cannot be made full counts as one.
fn is_network_path(path: &str) -> bool {
    if path.is_empty() {
        return false;
    }
    let Ok(full) = std::path::absolute(path) else { return true };
    let full = full.to_string_lossy();
    full.starts_with(r"\\") || full.starts_with("//")
}

/// The launch.exe a custom path means (the folder or the exe itself), if it exists. Never one on
/// a network share, which the original's `StartGameFromPath` refuses to start.
pub fn launch_exe_from_path(path: &str) -> Option<PathBuf> {
    if is_network_path(path) {
        return None;
    }
    let path = Path::new(path);
    let exe = if path.extension().is_some_and(|e| e.eq_ignore_ascii_case("exe")) {
        path.to_owned()
    } else {
        path.join("launch.exe")
    };
    let named_launch = exe.file_name().and_then(|n| n.to_str()).is_some_and(|n| n.eq_ignore_ascii_case("launch.exe"));
    (named_launch && exe.is_file()).then(|| std::path::absolute(&exe).unwrap_or(exe))
}

#[derive(Debug, PartialEq, Eq)]
pub enum StartResult {
    Started,
    /// Neither Steam nor a VRChat install is registered (on Linux: no Steam).
    NotFound,
    /// The custom path is not a launch.exe that exists.
    InvalidOverride,
    /// The process would not start.
    Failed,
}

fn start_process(program: &Path, args: &[String]) -> bool {
    info!("starting {} {args:?}", program.display());
    let mut command = std::process::Command::new(program);
    command.args(args);
    // A bare name, looked up on the PATH, has an empty parent, which is no folder to start in.
    if let Some(dir) = program.parent().filter(|dir| !dir.as_os_str().is_empty()) {
        command.current_dir(dir);
    }
    platform::detach(&mut command);
    match command.spawn() {
        Ok(_) => true,
        Err(e) => {
            warn!("failed to start {}: {e}", program.display());
            false
        }
    }
}

pub fn start(
    url: &str,
    config: &Config,
    desktop_mode: bool,
    profile: Option<u32>,
    previous: Option<&[String]>,
) -> StartResult {
    let args = with_profile(game_arguments(url, &config.launch_arguments, desktop_mode, previous), profile);
    if cfg!(windows) { start_on_windows(&args, config) } else { start_through_steam(&args) }
}

/// Steam's arguments for starting VRChat with these. Always through Steam where it is installed: a
/// VR game started any other way gets SteamVR's fallback controller bindings.
fn steam_arguments(args: &[String]) -> Vec<String> {
    ["-applaunch", VRCHAT_STEAM_APP_ID].into_iter().map(str::to_owned).chain(args.iter().cloned()).collect()
}

/// The steam.exe in the command the `steam` scheme opens with:
/// `"C:\Program Files (x86)\Steam\steam.exe" -- "%1"`.
fn steam_exe(handler: &str) -> Option<PathBuf> {
    static STEAM: LazyLock<Regex> = LazyLock::new(|| Regex::new(r#"(?i)^"(.+?\\steam\.exe)""#).unwrap());
    STEAM.captures(handler).map(|m| PathBuf::from(&m[1]))
}

/// The launch.exe in the command the `VRChat` scheme opens with:
/// `"C:\Program Files (x86)\Steam\steamapps\common\VRChat\launch.exe" "%1" %*`.
fn launch_exe(handler: &str) -> Option<String> {
    static LAUNCH: LazyLock<Regex> = LazyLock::new(|| Regex::new(r#"(?i)^"?(.+?\\launch\.exe)"?"#).unwrap());
    LAUNCH.captures(handler).map(|m| m[1].to_owned())
}

/// Linux, as the original: `steam` from the PATH, else the `steam.sh` in Steam's folder. It has no
/// custom VRChat folder there: a launch.exe needs the Proton that only Steam runs it in.
fn start_through_steam(args: &[String]) -> StartResult {
    let steam_args = steam_arguments(args);
    if start_process(Path::new("steam"), &steam_args) {
        return StartResult::Started;
    }
    match platform::steam_install_dir().map(|steam| steam.join("steam.sh")).filter(|sh| sh.is_file()) {
        None => StartResult::NotFound,
        Some(sh) if start_process(&sh, &steam_args) => StartResult::Started,
        Some(_) => StartResult::Failed,
    }
}

fn start_on_windows(args: &[String], config: &Config) -> StartResult {
    if !config.vrc_launch_path_override.trim().is_empty() {
        return match launch_exe_from_path(config.vrc_launch_path_override.trim()) {
            None => StartResult::InvalidOverride,
            Some(exe) if start_process(&exe, args) => StartResult::Started,
            Some(_) => StartResult::Failed,
        };
    }

    // Steam first.
    if let Some(steam) = platform::url_handler_command("steam").and_then(|c| steam_exe(&c))
        && steam.is_file()
    {
        if start_process(&steam, &steam_arguments(args)) {
            return StartResult::Started;
        }
        warn!("failed to start VRChat from Steam");
    }

    if let Some(exe) =
        platform::url_handler_command("VRChat").and_then(|c| launch_exe(&c)).and_then(|p| launch_exe_from_path(&p))
    {
        return if start_process(&exe, args) { StartResult::Started } else { StartResult::Failed };
    }
    StartResult::NotFound
}

/// How many VRChat processes run on this PC.
pub fn running_game_processes() -> usize {
    platform::processes_named(GAME_PROCESS).len()
}

/// The original's quit fix: ends VRChat only when exactly one copy runs, rather than guess which
/// one is hung. `another_runs` is whether the log of a client that did not quit is still being
/// written: then the one process left is that client, not the one that quit (upstream #1989).
pub fn quit(another_runs: bool) {
    if another_runs {
        info!("quit-fix: another VRChat client runs, leaving it alone");
        return;
    }
    let pids = platform::processes_named(GAME_PROCESS);
    info!("quit-fix: found {} VRChat process(es)", pids.len());
    if let [pid] = pids[..]
        && let Err(e) = platform::terminate(pid)
    {
        warn!("quit-fix: couldn't end VRChat: {e}");
    }
}

/// Hands the link to the running game over its URL pipe; whether it accepted.
#[cfg(windows)]
pub async fn open_in_running_game(url: &str) -> bool {
    open_in_running_game_on(url, platform::GAME_URL_PIPE).await
}

#[cfg(windows)]
pub async fn open_in_running_game_on(url: &str, pipe: &str) -> bool {
    match tokio::time::timeout(Duration::from_secs(5), platform::pipe_request(pipe, url.as_bytes())).await {
        Ok(Ok(answer)) => answer == 1,
        Ok(Err(e)) => {
            warn!("game pipe failed: {e}");
            false
        }
        Err(_) => {
            warn!("game pipe did not answer");
            false
        }
    }
}

/// The game's URL pipe is inside its Wine, out of the agent's reach, so the original has VRChat's
/// own launch.exe hand the link over from inside the running game (`TryOpenInstanceInVrc`); whether
/// that could be started. Its exit code says nothing reliable and is not waited for, or the self
/// invite a failure falls back to could be sent as well.
#[cfg(not(windows))]
pub async fn open_in_running_game(url: &str) -> bool {
    let url = url.to_owned();
    let Ok(Some(command)) = tokio::task::spawn_blocking(move || attach_command(&url)).await else { return false };
    // Tokio's, which reaps the child once it ends.
    match tokio::process::Command::from(command).stdin(std::process::Stdio::null()).spawn() {
        Ok(_) => true,
        Err(e) => {
            warn!("could not hand the link to VRChat: {e}");
            false
        }
    }
}

/// The original's command: enter the running game's user and mount namespaces (Steam's container,
/// which is the user's own, so this needs no privilege), take over the game's environment, and run
/// `launch.exe` with its Wine. `attach=1` has launch.exe forward to the running client.
#[cfg(not(windows))]
fn attach_command(url: &str) -> Option<std::process::Command> {
    const INNER: &str =
        r#"while IFS= read -r -d '' kv; do export "$kv"; done < "/proc/$1/environ"; exec wine "$2" "$3""#;
    let pid = attach_target()?.to_string();
    let steam = platform::steam_install_dir()?;
    let launch_exe = crate::launcher::steam_app_dir(&steam, VRCHAT_STEAM_APP_ID)
        .unwrap_or_else(|| steam.join("steamapps/common/VRChat"))
        .join("launch.exe");
    if !launch_exe.is_file() {
        warn!("cannot hand the link to VRChat: no {}", launch_exe.display());
        return None;
    }
    let url = if url.contains("attach=1") { url.to_owned() } else { format!("{url}&attach=1") };
    let mut command = std::process::Command::new("nsenter");
    command
        .args(["-t", &pid, "-U", "-m", "--preserve-credentials", "--", "/bin/bash", "-c", INNER, "_", &pid])
        .arg(launch_exe)
        .arg(url);
    Some(command)
}

/// The VRChat to hand a link to, as the original's `FindVRChatPid`: the one whose environment
/// names VRChat's Proton prefix, else any.
#[cfg(not(windows))]
fn attach_target() -> Option<u32> {
    let pids = platform::processes_named(GAME_PROCESS);
    let in_prefix = |pid: &u32| {
        let marker = format!("compatdata/{VRCHAT_STEAM_APP_ID}");
        std::fs::read(format!("/proc/{pid}/environ"))
            .is_ok_and(|environ| String::from_utf8_lossy(&environ).contains(&marker))
    };
    pids.iter().copied().find(in_prefix).or_else(|| pids.first().copied())
}

/// The open_instance action.
pub async fn open_instance(url: &str) -> Answer {
    if !is_valid_launch_url(url) {
        warn!("refusing a launch link that is not one: {url}");
        Answer::failed("Not a VRChat launch link")
    } else if open_in_running_game(url).await {
        Answer::ok()
    } else {
        Answer::failed("VRChat did not accept the instance")
    }
}

/// The launch_vrchat action.
pub async fn launch(launch: &LaunchVrchat, config: &Config) -> Answer {
    if !is_valid_launch_url(&launch.launch_url) {
        warn!("refusing a launch link that is not one: {}", launch.launch_url);
        return Answer::failed("Not a VRChat launch link");
    }
    if !launch.allow_second_instance && running_game_processes() > 0 {
        return Answer::status(ActionStatus::GameRunning, "");
    }
    let (url, config, desktop) = (launch.launch_url.clone(), config.clone(), launch.desktop_mode);
    // The original's runRestartCrashedGameFlow: the crashed game's own arguments, read on this PC.
    let previous = if launch.after_crash { game_arguments_seen().after_crash() } else { None };
    let profile = chosen_profile(launch);
    match tokio::task::spawn_blocking(move || start(&url, &config, desktop, profile, previous.as_deref())).await {
        Ok(StartResult::Started) => Answer::ok(),
        Ok(StartResult::NotFound) => Answer::failed(if cfg!(windows) {
            "VRChat was not found; set its folder with `vrcxd-agent setup --vrchat-path <folder>`"
        } else {
            "Steam was not found on this PC"
        }),
        Ok(StartResult::InvalidOverride) => {
            Answer::failed("The VRChat folder in the agent's settings has no launch.exe")
        }
        Ok(StartResult::Failed) | Err(_) => Answer::failed("VRChat would not start"),
    }
}

/// Whether VRChat and VR run (the original's ProcessMonitor, which watched vrchat and vrserver).
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct GameStatus {
    /// The processes were looked at. Until then `running` says nothing: a VRChat that outlived a
    /// restart of the agent is not to be reported as stopped (`live`).
    pub looked: bool,
    pub running: bool,
    pub steamvr_running: bool,
    /// The process that says so, so that a SteamVR restarted between two looks is seen as another one.
    pub vr_pid: Option<u32>,
    /// VRChat ran at some point since the agent started, so a stop means it closed.
    pub ran: bool,
    /// Nobody wears the headset, while OpenVR is on (set by the vr module).
    pub hmd_afk: bool,
    /// The game process watched, so another VRChat taking its place is a change the server hears
    /// of: what it was started with goes out with the state.
    pub pid: Option<u32>,
}

/// Whether a process of this name means VR runs, which the server and the app launcher know as
/// SteamVR running: SteamVR's server, and on Linux also the runtimes that stand in its place, as the
/// original's `AppApiElectron.IsSteamVRRunning` counts them (Monado, and WiVRn under any prefix).
fn is_vr_runtime(name: &str) -> bool {
    if cfg!(windows) {
        name.eq_ignore_ascii_case("vrserver.exe")
    } else {
        name == "vrserver" || name == "monado-service" || name.ends_with("wivrn-server")
    }
}

/// While VRChat runs, waits on its process (waking every 10 seconds to look at SteamVR); while it
/// does not, looks every 5 seconds.
pub async fn watch(tx: std::sync::Arc<watch::Sender<GameStatus>>) {
    loop {
        let look = tokio::task::spawn_blocking(|| {
            let processes = platform::process_names();
            // There are always some: the list could not be had, which does not say VRChat stopped.
            if processes.is_empty() {
                return None;
            }
            let game: Vec<u32> = processes
                .iter()
                .filter(|(_, name)| name.eq_ignore_ascii_case(GAME_PROCESS))
                .map(|(pid, _)| *pid)
                .collect();
            // Before the state goes out: it carries the arguments, and a crash relaunch follows it.
            let mut seen = game_arguments_seen();
            let watched = seen.choose(&game);
            seen.observe(watched, platform::process_arguments);
            // As the original's AppendDesktopMode: `--no-vr` is desktop mode even when the log's
            // "VR Disabled" line was written before the agent started and is never read by it.
            if seen.running_no_vr() {
                crate::vr::set_game_no_vr(true);
            }
            drop(seen);
            let vr = processes.iter().find(|(_, name)| is_vr_runtime(name));
            Some((watched, vr.map(|(pid, _)| *pid)))
        })
        .await;
        let Ok(Some((game, vr_pid))) = look else {
            warn!("could not look at the running processes, trying again");
            tokio::time::sleep(Duration::from_secs(5)).await;
            continue;
        };
        tx.send_if_modified(|status| {
            let next = GameStatus {
                looked: true,
                running: game.is_some(),
                steamvr_running: vr_pid.is_some(),
                vr_pid,
                ran: status.ran || game.is_some(),
                hmd_afk: status.hmd_afk && vr_pid.is_some(),
                pid: game,
            };
            std::mem::replace(status, next) != next
        });
        match game {
            Some(pid) => {
                let _ =
                    tokio::task::spawn_blocking(move || platform::wait_for_exit(pid, Duration::from_secs(10))).await;
            }
            None => tokio::time::sleep(Duration::from_secs(5)).await,
        }
    }
}

#[cfg(test)]
mod tests {
    //! The Qt app's `test_game_launcher.cpp`.
    use super::*;

    #[test]
    fn the_log_folders_wine_prefix_comes_first() {
        let pfx = Path::new("/games/compatdata/438100/pfx");
        let logs = pfx.join("drive_c/users/steamuser/AppData/LocalLow/VRChat/VRChat");
        let config = Config { vrchat_log_dir: logs.display().to_string(), ..Default::default() };
        assert_eq!(wine_prefixes(&config).first().map(PathBuf::as_path), Some(pfx));
    }

    /// The table the server's `LaunchUrl.IsValid` is held to as well.
    #[test]
    fn every_case_of_the_shared_launch_link_table_is_judged_as_the_server_judges_it() {
        let table: serde_json::Value =
            serde_json::from_str(include_str!("../../server/Common/Protos/launch-url-cases.json")).unwrap();
        let cases = table["cases"].as_array().unwrap();
        assert!(cases.len() > 10);
        for case in cases {
            let url = case["url"].as_str().unwrap();
            assert_eq!(is_valid_launch_url(url), case["valid"].as_bool().unwrap(), "{url:?}");
        }
    }

    #[test]
    fn arguments_follow_the_original_order() {
        let url = "vrchat://launch?ref=vrcx.app&id=a";
        assert_eq!(game_arguments(url, "", false, None), vec![url]);
        assert_eq!(game_arguments(url, "--fps=144 \"--a b\"", true, None), vec![url, "--fps=144", "--a b", "--no-vr"]);
    }

    fn owned(args: &[&str]) -> Vec<String> {
        args.iter().map(|s| (*s).to_owned()).collect()
    }

    // A desktop launch came up in VR, and a launch into an instance ended up in another one: the
    // link and the options reached the game escaped and run together.
    #[test]
    fn upstream_16_60_99_100_the_link_and_desktop_mode_reach_the_game_as_arguments_of_their_own() {
        let url = "vrchat://launch?ref=vrcx.app&id=wrld_a:20564~private(usr_b)~nonce(c)&shortName=d";
        assert!(is_valid_launch_url(url));
        assert_eq!(game_arguments(url, "", true, None), vec![url, "--no-vr"]);
        assert_eq!(game_arguments(url, "--fps=90", true, None), vec![url, "--fps=90", "--no-vr"]);
        assert!(has_no_vr(&game_arguments(url, "", true, None)));
    }

    // Launched straight from its folder, the game had SteamVR's fallback bindings and no finger
    // tracking; and a change of the registered command left launching with nothing to start.
    #[test]
    fn upstream_89_101_199_vrchat_is_started_through_steam_or_its_registered_launcher() {
        let args = owned(&["vrchat://launch?ref=vrcx.app&id=a", "--fps=90"]);
        assert_eq!(steam_arguments(&args), ["-applaunch", "438100", "vrchat://launch?ref=vrcx.app&id=a", "--fps=90"]);
        assert_eq!(
            steam_exe(r#""C:\Program Files (x86)\Steam\steam.exe" -- "%1""#),
            Some(PathBuf::from(r"C:\Program Files (x86)\Steam\steam.exe"))
        );
        assert_eq!(steam_exe(r#""C:\Other\app.exe" "%1""#), None);
        let launcher = r"C:\Program Files (x86)\Steam\steamapps\common\VRChat\launch.exe";
        for handler in [format!(r#""{launcher}" "%1" %*"#), launcher.to_owned()] {
            assert_eq!(launch_exe(&handler).as_deref(), Some(launcher));
        }
        assert_eq!(launch_exe(r#""C:\VRChat\VRChat.exe" "%1""#), None);
    }

    // VRChat's own --affinity did nothing when it was in the launch options.
    #[test]
    fn upstream_634_the_affinity_option_reaches_the_game_as_it_was_written() {
        let url = "vrchat://launch?ref=vrcx.app&id=a";
        let args = game_arguments(url, "--affinity=FFFF  --process-priority=2", false, None);
        assert_eq!(args, vec![url, "--affinity=FFFF", "--process-priority=2"]);
        assert_eq!(relaunch_arguments(&owned(&["VRChat.exe", "--affinity=FFFF"])), ["--affinity=FFFF"]);
    }

    // The game was started without Easy Anti-Cheat and could not load into a world: only VRChat's
    // launch.exe starts it, never VRChat.exe.
    #[test]
    fn upstream_321_386_a_custom_vrchat_folder_starts_the_anti_cheat_launcher_not_the_game() {
        let dir = tempfile::tempdir().unwrap();
        let game = dir.path().join("VRChat.exe");
        std::fs::write(&game, b"").unwrap();
        assert_eq!(launch_exe_from_path(&dir.path().to_string_lossy()), None);
        assert_eq!(launch_exe_from_path(&game.to_string_lossy()), None);

        let launcher = dir.path().join("launch.exe");
        std::fs::write(&launcher, b"").unwrap();
        assert_eq!(launch_exe_from_path(&dir.path().to_string_lossy()), Some(std::path::absolute(&launcher).unwrap()));
    }

    #[test]
    fn upstream_645_a_relaunch_after_a_crash_keeps_the_crashed_games_profile() {
        let url = "vrchat://launch?ref=vrcx.app&id=a";
        // The crashed game ran in profile 2; the PC's own arguments name profile 1.
        let previous = owned(&["--fps=90", "--profile=2"]);
        assert_eq!(
            game_arguments(url, "--fps=144 --profile=1", false, Some(&previous)),
            vec![url, "--fps=90", "--profile=2"]
        );
        // It ran with none (profile 0): none is added, and the PC's is left out.
        assert_eq!(game_arguments(url, "--profile=1 --fps=144", false, Some(&[])), vec![url, "--fps=144"]);
        // Not known: the PC's arguments as they are.
        assert_eq!(game_arguments(url, "--profile=1", false, None), vec![url, "--profile=1"]);
    }

    #[test]
    fn upstream_1989_a_second_client_does_not_take_the_first_ones_place() {
        let mut seen = GameArguments::default();
        let look = |seen: &mut GameArguments, games: &[u32]| {
            let watched = seen.choose(games);
            seen.observe(watched, |pid| Some(owned(&["VRChat.exe", if pid == 1 { "--no-vr" } else { "--profile=2" }])));
            watched
        };
        assert_eq!(look(&mut seen, &[1]), Some(1));
        assert!(seen.running_no_vr());
        // Listed first, but the other one still runs.
        assert_eq!(look(&mut seen, &[2, 1]), Some(1));
        assert_eq!(seen.after_crash(), None);
        assert!(!seen.running_no_vr(), "the second one may be in VR");
        assert_eq!(look(&mut seen, &[2]), Some(2));
        assert_eq!(look(&mut seen, &[]), None);
        assert_eq!(seen.after_crash(), Some(owned(&["--profile=2"])));
    }

    #[test]
    fn upstream_645_a_relaunch_after_a_crash_takes_no_other_profile() {
        let launch = LaunchVrchat { profile: Some(4), ..Default::default() };
        assert_eq!(chosen_profile(&launch), Some(4));
        assert_eq!(chosen_profile(&LaunchVrchat { after_crash: true, ..launch }), None);
        assert_eq!(chosen_profile(&LaunchVrchat::default()), None);
    }

    // The profile is chosen in the launch options.
    #[test]
    fn upstream_1968_1986_a_chosen_profile_stands_in_place_of_the_pcs_own() {
        let url = "vrchat://launch?ref=vrcx.app&id=a";
        let launch = |configured, profile| with_profile(game_arguments(url, configured, true, None), profile);
        assert_eq!(launch("--profile=1 --fps=144", Some(2)), vec![url, "--fps=144", "--no-vr", "--profile=2"]);
        // Profile 0 is a choice too, not the lack of one.
        assert_eq!(launch("--profile=1", Some(0)), vec![url, "--no-vr", "--profile=0"]);
        assert_eq!(launch("", Some(u32::MAX)), vec![url, "--no-vr", "--profile=4294967295"]);
        // Only that argument, not one that begins like it.
        assert_eq!(launch("--profile-log=a", Some(3)), vec![url, "--profile-log=a", "--no-vr", "--profile=3"]);
        // None chosen: the PC's arguments as they are.
        assert_eq!(launch("--profile=1 --fps=144", None), vec![url, "--profile=1", "--fps=144", "--no-vr"]);
        assert!(crate::actions::capabilities().contains(&crate::proto::Capability::LaunchProfile));
    }

    #[test]
    fn a_relaunch_after_a_crash_uses_the_crashed_games_arguments_and_mode() {
        let url = "vrchat://launch?ref=vrcx.app&id=a";
        // The original's launchGame(..., previousArguments): they stand in place of the PC's
        // arguments and of the desktop mode asked for, both ways.
        let desktop = owned(&["--no-vr", "--osc=9000:127.0.0.1:9001"]);
        assert_eq!(
            game_arguments(url, "--fps=144", false, Some(&desktop)),
            vec![url, "--no-vr", "--osc=9000:127.0.0.1:9001"]
        );
        let vr = owned(&["--fps=90"]);
        assert_eq!(game_arguments(url, "--fps=144", true, Some(&vr)), vec![url, "--fps=90"]);
        // None to use again: the PC's arguments and the mode asked for, as any launch.
        assert_eq!(game_arguments(url, "--fps=144", true, Some(&[])), vec![url, "--fps=144", "--no-vr"]);
    }

    #[test]
    fn upstream_645_the_relaunch_arguments_leave_out_the_exe_the_link_and_the_timestamp() {
        // The original's GetRelaunchArguments.
        let args = owned(&[
            r"C:\Games\VRChat\VRChat.exe",
            "vrchat://launch?ref=vrcx.app&id=wrld_1:1",
            "--profile=3",
            "--startup-begin-ts=1764400000",
            "--no-vr",
            "VRChat://launch?id=wrld_2:2",
        ]);
        assert_eq!(relaunch_arguments(&args), vec!["--profile=3", "--no-vr"]);
        assert!(has_no_vr(&relaunch_arguments(&args)));
        assert!(relaunch_arguments(&owned(&["VRChat.exe"])).is_empty());
        assert!(relaunch_arguments(&[]).is_empty());
        assert!(!has_no_vr(&owned(&["--no-vr-please", "--fps=90"])));
    }

    #[test]
    fn the_arguments_line_quotes_what_has_a_space() {
        assert_eq!(
            arguments_line(&owned(&["--fps=90", "--log file=a b", "--no-vr"])),
            "--fps=90 \"--log file=a b\" --no-vr"
        );
        assert_eq!(arguments_line(&[]), "");
    }

    #[test]
    fn upstream_645_the_crashed_games_arguments_are_kept_until_another_game_exits() {
        let read = |argument: &'static str| move |_| Some(vec!["VRChat.exe".to_owned(), argument.to_owned()]);
        let mut seen = GameArguments::default();
        assert_eq!(seen.after_crash(), None);
        assert_eq!(seen.last(), None);
        seen.observe(Some(10), read("--profile=2"));
        // Still running: nothing to relaunch with yet, but it is what the launch options show.
        assert_eq!(seen.after_crash(), None);
        assert_eq!(seen.last(), Some(&owned(&["--profile=2"])[..]));
        seen.observe(Some(10), |_| panic!("read once per process"));
        seen.observe(None, |_| unreachable!());
        assert_eq!(seen.after_crash(), Some(owned(&["--profile=2"])));
        assert_eq!(seen.last(), Some(&owned(&["--profile=2"])[..]));

        // A second VRChat starting does not replace it; its own exit does.
        seen.observe(Some(11), read("--fps=90"));
        assert_eq!(seen.after_crash(), Some(owned(&["--profile=2"])));
        assert_eq!(seen.last(), Some(&owned(&["--fps=90"])[..]));
        seen.observe(None, |_| unreachable!());
        assert_eq!(seen.after_crash(), Some(owned(&["--fps=90"])));

        // Arguments that could not be read: not known.
        seen.observe(Some(12), |_| None);
        assert_eq!(seen.last(), None);
        seen.observe(None, |_| unreachable!());
        assert_eq!(seen.after_crash(), None);
    }

    #[test]
    fn a_running_game_started_with_no_vr_is_in_desktop_mode() {
        let read = |argument: &'static str| move |_| Some(vec!["VRChat.exe".to_owned(), argument.to_owned()]);
        let mut seen = GameArguments::default();
        assert!(!seen.running_no_vr());
        seen.observe(Some(10), read("--no-vr"));
        assert!(seen.running_no_vr());
        // Only while it runs: the next game says for itself.
        seen.observe(None, |_| unreachable!());
        assert!(!seen.running_no_vr());
        assert!(has_no_vr(seen.last().unwrap()));
        seen.observe(Some(11), read("--fps=90"));
        assert!(!seen.running_no_vr());
        seen.observe(Some(12), |_| None);
        assert!(!seen.running_no_vr());
    }

    #[test]
    fn this_process_arguments_can_be_read() {
        let args = platform::process_arguments(std::process::id()).expect("readable");
        assert!(!args.is_empty());
    }

    #[test]
    fn split_command_matches_qt() {
        assert_eq!(split_command("  a   b  "), vec!["a", "b"]);
        assert_eq!(split_command(r#"say """hi""" "x y""#), vec!["say", "\"hi\"", "x y"]);
        assert_eq!(split_command(r#"a "" b"#), vec!["a", "b"]);
    }

    // The path override may name VRChat's folder or the program in it.
    #[test]
    fn upstream_341_a_custom_path_is_the_folder_or_its_launch_exe() {
        let dir = tempfile::tempdir().unwrap();
        let folder = dir.path().to_string_lossy().into_owned();
        assert!(launch_exe_from_path(&folder).is_none());
        let exe = dir.path().join("launch.exe");
        let other = dir.path().join("other.exe");
        std::fs::write(&exe, b"").unwrap();
        std::fs::write(&other, b"").unwrap();
        let expected = std::path::absolute(&exe).unwrap();
        assert_eq!(launch_exe_from_path(&folder), Some(expected.clone()));
        assert_eq!(launch_exe_from_path(&exe.to_string_lossy()), Some(expected));
        assert!(launch_exe_from_path(&other.to_string_lossy()).is_none());
    }

    #[test]
    fn a_launch_exe_on_a_network_share_is_refused() {
        // The original's IsNetworkPath, before the path is looked at.
        assert!(is_network_path("//host/share/VRChat"));
        assert!(is_network_path("//host/share/VRChat/launch.exe"));
        assert!(launch_exe_from_path("//host/share/VRChat/launch.exe").is_none());
        #[cfg(windows)]
        {
            assert!(is_network_path(r"\\host\share\launch.exe"));
            assert!(is_network_path(r"\\?\UNC\host\share\launch.exe"));
            assert!(launch_exe_from_path(r"\\host\share\launch.exe").is_none());
        }
        assert!(!is_network_path(""));
        let dir = tempfile::tempdir().unwrap();
        assert!(!is_network_path(&dir.path().to_string_lossy()));
        assert!(!is_network_path("VRChat/launch.exe"));
    }

    #[cfg(windows)]
    #[tokio::test]
    async fn the_game_pipe_gets_the_link_and_its_answer_counts() {
        use tokio::io::{AsyncReadExt, AsyncWriteExt};
        use tokio::net::windows::named_pipe::ServerOptions;
        for accepted in [true, false] {
            let name = format!(r"\\.\pipe\vrcxd-agent-test-{}-{accepted}", std::process::id());
            let mut server = ServerOptions::new().first_pipe_instance(true).create(&name).unwrap();
            let game = tokio::spawn(async move {
                server.connect().await.unwrap();
                let mut buf = [0u8; 64];
                let n = server.read(&mut buf).await.unwrap();
                server.write_all(&[u8::from(accepted)]).await.unwrap();
                buf[..n].to_vec()
            });
            assert_eq!(open_in_running_game_on("vrchat://launch?ref=vrcx.app&id=a", &name).await, accepted);
            assert_eq!(game.await.unwrap(), b"vrchat://launch?ref=vrcx.app&id=a");
        }
        assert!(!open_in_running_game_on("x", r"\\.\pipe\vrcxd-agent-test-nobody").await);
    }

    // Linux users could not start VRChat from the app: under Proton it is Steam that runs it.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_804_the_linux_agent_launches_vrchat_through_steam() {
        use crate::platform::tests::{fake_programs, in_child};
        let dir = tempfile::tempdir().unwrap();
        // Whichever of the two the agent asks, nothing real starts.
        let path = fake_programs(dir.path(), &["steam", "xdg-open"]);
        let test = concat!(module_path!(), "::upstream_804_the_linux_agent_launches_vrchat_through_steam");
        let variables = [("PATH", path.as_os_str()), ("HOME", dir.path().as_os_str())];
        if !in_child(test, &variables) {
            return;
        }
        let calls = PathBuf::from(std::env::var_os("HOME").unwrap()).join("calls");

        let result = start("vrchat://launch?ref=vrcx.app&id=a", &Config::default(), false, None, None);

        assert_eq!(result, StartResult::Started);
        for _ in 0..100 {
            if calls.exists() {
                break;
            }
            std::thread::sleep(Duration::from_millis(50));
        }
        assert_eq!(
            std::fs::read_to_string(calls).unwrap().trim(),
            "steam -applaunch 438100 vrchat://launch?ref=vrcx.app&id=a"
        );
    }

    // With no `steam` on the PATH, Steam's own script is run; a custom VRChat folder is Windows'.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_804_without_steam_on_the_path_its_own_script_starts_vrchat() {
        use crate::platform::tests::{fake_programs, in_child};
        use std::os::unix::fs::PermissionsExt;
        let dir = tempfile::tempdir().unwrap();
        let empty = dir.path().join("empty");
        std::fs::create_dir(&empty).unwrap();
        let test = concat!(module_path!(), "::upstream_804_without_steam_on_the_path_its_own_script_starts_vrchat");
        // Nothing but the empty folder, so no real Steam is found.
        if !in_child(test, &[("PATH", empty.as_os_str()), ("HOME", dir.path().as_os_str())]) {
            return;
        }
        let home = PathBuf::from(std::env::var_os("HOME").unwrap());
        let config = Config { vrc_launch_path_override: "/games/VRChat".into(), ..Default::default() };
        let url = "vrchat://launch?ref=vrcx.app&id=a";
        assert_eq!(start(url, &config, true, None, None), StartResult::NotFound);

        let steam = home.join(".local/share/Steam");
        std::fs::create_dir_all(&steam).unwrap();
        // Writes `steam.sh` where the other stand-ins are, and it is moved into Steam's folder.
        fake_programs(&home, &["steam.sh"]);
        std::fs::rename(home.join("bin/steam.sh"), steam.join("steam.sh")).unwrap();
        assert_eq!(std::fs::metadata(steam.join("steam.sh")).unwrap().permissions().mode() & 0o111, 0o111);

        assert_eq!(start(url, &config, true, None, None), StartResult::Started);

        let calls = home.join("calls");
        for _ in 0..100 {
            if std::fs::read_to_string(&calls).is_ok_and(|c| c.ends_with('\n')) {
                break;
            }
            std::thread::sleep(Duration::from_millis(50));
        }
        assert_eq!(std::fs::read_to_string(calls).unwrap().trim(), format!("steam.sh -applaunch 438100 {url} --no-vr"));
    }

    // "Open in Game" on Linux: VRChat's launch.exe, run inside the running game's namespaces.
    #[cfg(target_os = "linux")]
    #[tokio::test]
    async fn upstream_1837_a_link_is_handed_to_the_running_game_by_its_launch_exe() {
        use crate::platform::tests::{fake_programs, in_child};
        use std::os::unix::process::CommandExt;
        let dir = tempfile::tempdir().unwrap();
        // A stand-in: no namespace is entered and nothing of Wine runs.
        let path = fake_programs(dir.path(), &["nsenter"]);
        let test = concat!(module_path!(), "::upstream_1837_a_link_is_handed_to_the_running_game_by_its_launch_exe");
        if !in_child(test, &[("PATH", path.as_os_str()), ("HOME", dir.path().as_os_str())]) {
            return;
        }
        let home = PathBuf::from(std::env::var_os("HOME").unwrap());
        let steam = home.join(".local/share/Steam");
        // VRChat in a second library, as Steam records it.
        let apps = home.join("games/steamapps");
        let vrchat = apps.join("common/VRChat");
        std::fs::create_dir_all(&vrchat).unwrap();
        std::fs::create_dir_all(steam.join("config")).unwrap();
        std::fs::write(
            steam.join("config/libraryfolders.vdf"),
            format!("\"libraryfolders\"\n{{\n\"0\"\n{{\n\"path\"\t\t\"{}\"\n}}\n}}\n", home.join("games").display()),
        )
        .unwrap();
        std::fs::write(
            apps.join("appmanifest_438100.acf"),
            "\"AppState\"\n{\n\"appid\"\t\t\"438100\"\n\"installdir\"\t\t\"VRChat\"\n}\n",
        )
        .unwrap();
        let game = home.join(GAME_PROCESS);
        std::os::unix::fs::symlink("/bin/sleep", &game).unwrap();
        let mut child = std::process::Command::new(&game)
            .arg0("sleep")
            .arg("30")
            .env("STEAM_COMPAT_DATA_PATH", apps.join("compatdata/438100"))
            .spawn()
            .unwrap();
        let url = "vrchat://launch?ref=vrcx.app&id=a";

        let without_launch_exe = open_instance(url).await;
        std::fs::write(vrchat.join("launch.exe"), b"").unwrap();
        let answer = open_instance(url).await;

        let calls = home.join("calls");
        for _ in 0..100 {
            if std::fs::read_to_string(&calls).is_ok_and(|c| c.ends_with('\n')) {
                break;
            }
            std::thread::sleep(Duration::from_millis(50));
        }
        let pid = child.id();
        let _ = child.kill();
        let _ = child.wait();
        assert_eq!(without_launch_exe.status, ActionStatus::Failed);
        assert_eq!(answer, Answer::ok());
        let called = std::fs::read_to_string(calls).unwrap();
        let entered = format!("nsenter -t {pid} -U -m --preserve-credentials -- /bin/bash -c ");
        let handed = format!(" _ {pid} {} {url}&attach=1\n", vrchat.join("launch.exe").display());
        assert!(called.starts_with(&entered) && called.ends_with(&handed), "{called}");
        assert_eq!(called.lines().count(), 1, "{called}");
    }

    // Monado and WiVRn are VR runtimes in SteamVR's place; their other programs are not.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_1212_monado_and_wivrn_count_as_vr_running_on_linux() {
        for name in ["vrserver", "monado-service", "wivrn-server"] {
            assert!(is_vr_runtime(name), "{name}");
        }
        for name in ["monado-cli", "wivrn-dashboard", "vrserver.exe", "steam"] {
            assert!(!is_vr_runtime(name), "{name}");
        }
    }

    // A game played through WiVRn was taken for a desktop one: VR counted as running only with
    // SteamVR's or Monado's process, and WiVRn has a server of its own.
    #[cfg(target_os = "linux")]
    #[tokio::test]
    async fn upstream_1212_a_running_wivrn_server_counts_as_vr_running() {
        use crate::platform::tests::in_child;
        use std::os::unix::process::CommandExt;
        let dir = tempfile::tempdir().unwrap();
        let test = concat!(module_path!(), "::upstream_1212_a_running_wivrn_server_counts_as_vr_running");
        // What the watcher keeps about the game is in the agent's data folder: not this PC's.
        if !in_child(test, &[("XDG_STATE_HOME", dir.path().as_os_str())]) {
            return;
        }
        // A link, so the process has WiVRn's name without WiVRn being installed.
        let server = dir.path().join("wivrn-server");
        std::os::unix::fs::symlink("/bin/sleep", &server).unwrap();
        let mut child = std::process::Command::new(&server).arg0("sleep").arg("30").spawn().unwrap();
        let (tx, mut status) = watch::channel(GameStatus::default());
        let watcher = tokio::spawn(watch(std::sync::Arc::new(tx)));

        let seen = tokio::time::timeout(Duration::from_secs(5), status.wait_for(|s| s.steamvr_running)).await.is_ok();

        watcher.abort();
        let _ = child.kill();
        let _ = child.wait();
        assert!(seen);
    }
}
