//! The app launcher (the original's `AutoAppLaunchManager`): when VRChat starts, the shortcuts in
//! `<agent data>/startup` start too, with those in `startup/vr` or `startup/desktop` by whether
//! SteamVR runs, and Steam `.url` shortcuts as `steam://launch/<appid>`. What it started is
//! followed down its process tree and, with "close on exit", closed when VRChat closes.

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use tokio::sync::watch;
use tracing::{info, warn};

use crate::actions::folders;
use crate::game::GameStatus;
use crate::settings::Settings;

/// ShellLinkHeader's first bytes.
const LNK_SIGNATURE: [u8; 4] = [0x4C, 0x00, 0x00, 0x00];
/// An Internet shortcut's first line.
const URL_HEADER: &[u8] = b"[{000214A0-0000-0000-C000-000000000046}]";

/// The startup folder and its two platform folders, made if missing.
pub fn folders() -> (PathBuf, PathBuf, PathBuf) {
    let root = folders::shortcuts();
    let (desktop, vr) = (root.join("desktop"), root.join("vr"));
    for dir in [&root, &desktop, &vr] {
        let _ = std::fs::create_dir_all(dir);
    }
    (root, desktop, vr)
}

fn starts_with(path: &Path, header: &[u8]) -> bool {
    use std::io::Read;
    let mut head = vec![0u8; header.len()];
    std::fs::File::open(path).and_then(|mut f| f.read_exact(&mut head)).is_ok() && head == header
}

/// FindShortcutFiles: the .lnk-style shortcuts (on Linux also `.desktop` files and executables),
/// and the app ids of Steam shortcuts.
pub fn shortcuts_in(dir: &Path) -> (Vec<PathBuf>, Vec<String>) {
    let (mut files, mut steam) = (Vec::new(), Vec::new());
    let Ok(entries) = std::fs::read_dir(dir) else { return (files, steam) };
    let mut paths: Vec<_> = entries.filter_map(Result::ok).map(|e| e.path()).filter(|p| p.is_file()).collect();
    paths.sort();
    for path in paths {
        if starts_with(&path, &LNK_SIGNATURE) {
            files.push(path);
        } else if starts_with(&path, URL_HEADER) {
            let text = std::fs::read_to_string(&path).unwrap_or_default();
            if let Some(id) = text.lines().find_map(|l| l.strip_prefix("URL=steam://rungameid/")) {
                steam.push(id.trim().to_string());
            }
        } else {
            // Ok: a program to start; Err: a Steam app id.
            match proc::shortcut(&path) {
                Some(Ok(())) => files.push(path),
                Some(Err(id)) => steam.push(id),
                None => {}
            }
        }
    }
    (files, steam)
}

/// The quoted values on a VDF/ACF line: `"path"  "D:\\Steam"` gives ["path", "D:\\Steam"].
fn quoted(line: &str) -> Vec<&str> {
    line.split('"').skip(1).step_by(2).collect()
}

/// The `steamapps` folders of Steam's libraries, from `config/libraryfolders.vdf`.
pub fn steam_libraries(steam: &Path) -> Vec<PathBuf> {
    let vdf = std::fs::read_to_string(steam.join("config").join("libraryfolders.vdf")).unwrap_or_default();
    vdf.lines()
        .filter_map(|line| match quoted(line).as_slice() {
            ["path", path] => Some(PathBuf::from(path.replace("\\\\", "\\")).join("steamapps")),
            _ => None,
        })
        .filter(|l| l.is_dir())
        .collect()
}

/// GetPathWithAppId: `<library>/steamapps/common/<installdir>` of an installed Steam app.
pub fn steam_app_dir(steam: &Path, app_id: &str) -> Option<PathBuf> {
    for library in steam_libraries(steam) {
        let Ok(acf) = std::fs::read_to_string(library.join(format!("appmanifest_{app_id}.acf"))) else { continue };
        let value = |key: &str| {
            acf.lines()
                .find_map(|l| matches!(quoted(l).as_slice(), [k, _] if *k == key).then(|| quoted(l)[1].to_string()))
        };
        if value("appid").as_deref() != Some(app_id) {
            continue;
        }
        let dir = library.join("common").join(value("installdir")?);
        if dir.is_dir() {
            return Some(dir);
        }
    }
    None
}

/// What the launcher started: by shortcut path, the processes of its tree still running, each
/// with the time it started. The original keeps the id alone, but an id is given to a new process
/// once its own has ended, and closing "what was started" by id then closed a stranger.
#[derive(Default)]
struct Started(HashMap<String, HashMap<u32, u64>>);

impl Started {
    /// UpdateChildProcesses: children join their parent's set, ended processes leave it.
    fn update(&mut self, table: &[Entry]) {
        self.0.retain(|_, pids| {
            let recursive = pids.len() == 1;
            for process in pids.clone() {
                pids.extend(children(table, process, recursive));
                if !is_running(table, process) {
                    pids.remove(&process.0);
                }
            }
            !pids.is_empty()
        });
    }

    /// KillChildProcesses.
    fn kill_all(&mut self, table: &[Entry]) {
        self.update(table);
        for (pid, started) in self.0.values().flatten() {
            kill_tree(table, (*pid, *started));
        }
        self.0.clear();
    }

    /// The process table is only read while something is followed.
    fn refresh(&mut self, kill: bool) {
        if self.0.is_empty() {
            return;
        }
        let table = proc::table();
        if kill { self.kill_all(&table) } else { self.update(&table) }
    }
}

/// How long after VRChat started a SteamVR that turns up still counts as this game's.
const VR_MAY_FOLLOW: Duration = Duration::from_secs(120);

/// OnProcessStarted: what is in the startup folder and in the one of the platform.
fn launch(started: &Arc<Mutex<Started>>, settings: &Settings, steamvr: bool) -> bool {
    let (root, desktop, vr) = folders();
    started.lock().unwrap_or_else(|e| e.into_inner()).refresh(settings.app_launcher_kill_on_exit);
    start_from(started, settings, &[&root, if steamvr { &vr } else { &desktop }])
}

/// The VR folder's apps, for a SteamVR that came up after VRChat did; what already runs stays.
fn launch_late_vr(started: &Arc<Mutex<Started>>, settings: &Settings) -> bool {
    let (_, _, vr) = folders();
    started.lock().unwrap_or_else(|e| e.into_inner()).refresh(false);
    start_from(started, settings, &[&vr])
}

/// Whether the VR folder is still to be started. VRChat starts SteamVR itself when it is not
/// running, and a headset that streams the game brings it up along with it, so at the moment VRChat
/// is seen there may be none yet. The original looks only then. A game known to be in desktop mode
/// is left alone.
fn vr_came_late(until: Option<Instant>, game: GameStatus, no_vr: bool, now: Instant) -> bool {
    game.running && game.steamvr_running && !no_vr && until.is_some_and(|until| now <= until)
}

/// Starts the folders' shortcuts not running already, then their Steam games.
fn start_from(started: &Arc<Mutex<Started>>, settings: &Settings, folders: &[&Path]) -> bool {
    let (mut files, mut steam) = (Vec::new(), Vec::new());
    for folder in folders {
        let (more_files, more_steam) = shortcuts_in(folder);
        files.extend(more_files);
        steam.extend(more_steam);
    }
    {
        let mut started = started.lock().unwrap_or_else(|e| e.into_inner());
        for file in &files {
            let key = file.display().to_string();
            let stem = file.file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_default();
            if settings.app_launcher_run_once && proc::running_named(&stem) {
                continue;
            }
            if started.0.contains_key(&key) {
                continue;
            }
            match proc::start(file) {
                Some(process) => {
                    info!("app launcher started {key}");
                    started.0.insert(key, HashMap::from([process]));
                }
                None => warn!("app launcher could not start {key}"),
            }
        }
    }
    for id in steam.iter().cloned() {
        let started = started.clone();
        tokio::spawn(start_steam_game(id, started));
    }
    !(files.is_empty() && steam.is_empty())
}

/// StartSteamGame: steam://launch, then up to 10 seconds to find its process under the game's folder.
async fn start_steam_game(app_id: String, started: Arc<Mutex<Started>>) {
    if let Err(e) = crate::platform::open_url(&format!("steam://launch/{app_id}")) {
        warn!("app launcher could not start Steam game {app_id}: {e}");
    }
    let Some(dir) = crate::platform::steam_install_dir().and_then(|s| steam_app_dir(&s, &app_id)) else {
        warn!("app launcher: no install folder for Steam game {app_id}");
        return;
    };
    for _ in 0..10 {
        let found = tokio::task::spawn_blocking({
            let dir = dir.clone();
            move || proc::running_under(&dir)
        })
        .await
        .ok()
        .flatten();
        if let Some((process, path)) = found {
            info!("app launcher found Steam game {app_id}: {path} ({})", process.0);
            started.lock().unwrap_or_else(|e| e.into_inner()).0.insert(path, HashMap::from([process]));
            return;
        }
        tokio::time::sleep(Duration::from_secs(1)).await;
    }
    warn!("app launcher did not find Steam game {app_id} running after starting it");
}

/// Follows VRChat: starts the shortcuts when it starts (not when it already ran before the agent),
/// closes or keeps following them when it stops, and looks at the tree every second for five
/// seconds after a launch, then every minute. For two minutes after a launch without SteamVR it
/// also watches for one that comes up late (`vr_came_late`).
pub async fn run(mut game: watch::Receiver<GameStatus>) {
    let started = Arc::new(Mutex::new(Started::default()));
    // The game watcher's first look comes at once; a VRChat running by then started before the
    // agent, which the original leaves alone.
    tokio::time::sleep(Duration::from_secs(3)).await;
    let mut running = game.borrow_and_update().running;
    let mut fast_ticks = 0u32;
    let mut late_vr_until: Option<Instant> = None;
    loop {
        let status = *game.borrow();
        late_vr_until = late_vr_until.filter(|until| status.running && Instant::now() <= *until);
        if status.running == running && vr_came_late(late_vr_until, status, crate::vr::game_no_vr(), Instant::now()) {
            late_vr_until = None;
            let (settings, started) = (Settings::current(), started.clone());
            let late = move || settings.app_launcher_enabled && launch_late_vr(&started, &settings);
            if tokio::task::spawn_blocking(late).await.unwrap_or(false) {
                fast_ticks = 5;
            }
        }
        let wait = match fast_ticks {
            0 if late_vr_until.is_some() => Duration::from_secs(5),
            0 => Duration::from_secs(60),
            _ => Duration::from_secs(1),
        };
        tokio::select! {
            changed = game.changed() => {
                if changed.is_err() {
                    return;
                }
                let status = *game.borrow_and_update();
                if status.running == running {
                    continue;
                }
                running = status.running;
                let settings = Settings::current();
                late_vr_until = (status.running && !status.steamvr_running && settings.app_launcher_enabled)
                    .then(|| Instant::now() + VR_MAY_FOLLOW);
                let started = started.clone();
                let launched = tokio::task::spawn_blocking(move || {
                    if status.running {
                        settings.app_launcher_enabled && launch(&started, &settings, status.steamvr_running)
                    } else {
                        let mut started = started.lock().unwrap_or_else(|e| e.into_inner());
                        started.refresh(settings.app_launcher_kill_on_exit);
                        false
                    }
                })
                .await
                .unwrap_or(false);
                if launched {
                    fast_ticks = 5;
                }
            }
            () = tokio::time::sleep(wait) => {
                fast_ticks = fast_ticks.saturating_sub(1);
                let started = started.clone();
                let _ = tokio::task::spawn_blocking(move || started.lock().unwrap_or_else(|e| e.into_inner()).refresh(false)).await;
            }
        }
    }
}

// A shortcut may activate an existing instance. Only follow the process Windows
// returned for this launch, and only if it was created during the activation.
#[cfg(windows)]
fn activated_process(pid: u32, started: u64, before: u64, after: u64) -> Option<(u32, u64)> {
    (pid != 0 && started > before && started <= after).then_some((pid, started))
}

#[cfg(windows)]
fn packaged_id(target: &str) -> Option<&str> {
    let (folder, id) = target.rsplit_once('\\')?;
    if !folder.eq_ignore_ascii_case("::{4234d49b-0245-4df3-b780-3893943456e1}")
        && !folder.eq_ignore_ascii_case("shell:AppsFolder")
    {
        return None;
    }
    let (family, app) = id.split_once('!')?;
    (family.contains('_') && !app.is_empty()).then_some(id)
}

#[cfg(windows)]
mod proc {
    use std::path::Path;

    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::{CloseHandle, FILETIME, HANDLE};

    use windows_sys::Win32::System::Threading::{
        GetProcessId, GetProcessTimes, PROCESS_NAME_WIN32, PROCESS_QUERY_LIMITED_INFORMATION,
        QueryFullProcessImageNameW,
    };
    use windows_sys::Win32::UI::Shell::{SEE_MASK_NOCLOSEPROCESS, SHELLEXECUTEINFOW, ShellExecuteExW};
    use windows_sys::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;

    pub use super::Entry;
    use crate::platform::{open_process, wide};

    /// When the process was created, as the FILETIME's 64 bits; 0 when Windows does not say.
    ///
    /// # Safety
    /// `process` must be an open handle with PROCESS_QUERY_LIMITED_INFORMATION.
    unsafe fn created(process: HANDLE) -> u64 {
        let mut times = [FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 }; 4];
        let [created, exited, kernel, user] = &mut times;
        // SAFETY: the caller's handle; the four FILETIMEs are the call's to fill.
        if unsafe { GetProcessTimes(process, created, exited, kernel, user) } == 0 {
            return 0;
        }
        u64::from(times[0].dwHighDateTime) << 32 | u64::from(times[0].dwLowDateTime)
    }

    /// When the process with this id started; 0 when it cannot be opened (a protected process).
    fn start_time(pid: u32) -> u64 {
        let Some(process) = open_process(PROCESS_QUERY_LIMITED_INFORMATION, pid) else { return 0 };
        // SAFETY: an open handle with PROCESS_QUERY_LIMITED_INFORMATION.
        unsafe { created(process.as_raw_handle()) }
    }

    /// The process list with each process's start time, which takes opening every process.
    pub fn table() -> Vec<Entry> {
        crate::platform::processes()
            .into_iter()
            .map(|p| Entry { pid: p.pid, parent: p.parent, name: p.name, started: start_time(p.pid) })
            .collect()
    }

    /// Only .lnk and .url shortcuts.
    pub fn shortcut(_path: &Path) -> Option<Result<(), String>> {
        None
    }

    /// IsProcessRunning: any process named like the shortcut.
    pub fn running_named(stem: &str) -> bool {
        let exe = format!("{stem}.exe");
        table().iter().any(|e| e.name.eq_ignore_ascii_case(&exe) || e.name.eq_ignore_ascii_case(stem))
    }

    fn image_path(pid: u32) -> Option<String> {
        let process = open_process(PROCESS_QUERY_LIMITED_INFORMATION, pid)?;
        let mut buf = [0u16; 1024];
        let mut len = buf.len() as u32;
        // SAFETY: an open handle; the buffer's length is passed.
        let ok = unsafe {
            QueryFullProcessImageNameW(process.as_raw_handle(), PROCESS_NAME_WIN32, buf.as_mut_ptr(), &mut len)
        };
        (ok != 0).then(|| String::from_utf16_lossy(&buf[..len as usize]))
    }

    /// A process whose program is inside `dir`.
    pub fn running_under(dir: &Path) -> Option<((u32, u64), String)> {
        let prefix = dir.display().to_string().to_lowercase();
        table().into_iter().find_map(|e| {
            image_path(e.pid).filter(|p| p.to_lowercase().starts_with(&prefix)).map(|p| ((e.pid, e.started), p))
        })
    }

    /// Process.Start with UseShellExecute: the started process's id and start time, when the shell
    /// gives one.
    // ShellExecute can return a short-lived broker for an AppsFolder shortcut.
    // Activate the actual package instead so Windows tells us which PID it used.
    fn start_package(path: &Path) -> Option<Option<(u32, u64)>> {
        use windows::Win32::System::Com::{
            CLSCTX_LOCAL_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx, CoTaskMemFree,
            CoUninitialize,
        };
        use windows::Win32::UI::Shell::{
            AO_NONE, ApplicationActivationManager, BHID_LinkTargetItem, IApplicationActivationManager, IShellItem,
            SHCreateItemFromParsingName, SIGDN_DESKTOPABSOLUTEPARSING,
        };
        use windows::core::{HSTRING, PCWSTR};

        struct Apartment;
        impl Drop for Apartment {
            fn drop(&mut self) {
                // SAFETY: created only after successful initialization on this thread.
                unsafe { CoUninitialize() };
            }
        }
        fn now() -> u64 {
            // Windows process creation times are 100 ns ticks since 1601.
            let since_epoch = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap_or_default();
            116_444_736_000_000_000 + (since_epoch.as_nanos() / 100) as u64
        }
        // SAFETY: the shell interfaces and strings live inside this apartment.
        // GetDisplayName transfers a task-allocated string, freed after copying it.
        unsafe {
            CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok().ok()?;
            let _apartment = Apartment;
            let link: IShellItem = SHCreateItemFromParsingName(&HSTRING::from(path.as_os_str()), None).ok()?;
            let target: IShellItem = link.BindToHandler(None, &BHID_LinkTargetItem).ok()?;
            let name = target.GetDisplayName(SIGDN_DESKTOPABSOLUTEPARSING).ok()?;
            let text = name.to_string();
            CoTaskMemFree(Some(name.0.cast()));
            let text = text.ok()?;
            let id = HSTRING::from(super::packaged_id(&text)?);
            let manager: IApplicationActivationManager =
                CoCreateInstance(&ApplicationActivationManager, None, CLSCTX_LOCAL_SERVER).ok()?;
            let before = now();
            let pid = manager.ActivateApplication(&id, PCWSTR::null(), AO_NONE).ok()?;
            let after = now();
            Some(super::activated_process(pid, start_time(pid), before, after))
        }
    }

    pub fn start(path: &Path) -> Option<(u32, u64)> {
        if path.extension().is_some_and(|e| e.eq_ignore_ascii_case("lnk"))
            && let Some(process) = start_package(path)
        {
            return process;
        }
        let (file, verb) = (wide(path), wide("open"));
        // SAFETY: the strings are NUL-terminated and outlive the call; the process handle is closed.
        unsafe {
            let mut info: SHELLEXECUTEINFOW = std::mem::zeroed();
            info.cbSize = size_of::<SHELLEXECUTEINFOW>() as u32;
            info.fMask = SEE_MASK_NOCLOSEPROCESS;
            info.lpVerb = verb.as_ptr();
            info.lpFile = file.as_ptr();
            info.nShow = SW_SHOWNORMAL;
            if ShellExecuteExW(&mut info) == 0 || info.hProcess.is_null() {
                return None;
            }
            let pid = GetProcessId(info.hProcess);
            let started = created(info.hProcess);
            CloseHandle(info.hProcess);
            (pid != 0).then_some((pid, started))
        }
    }
}

/// A running process: its id, its parent's, its program's name, and when it started (in the
/// system's own unit, only ever compared; 0 when the system would not say).
pub struct Entry {
    pub pid: u32,
    pub parent: u32,
    pub name: String,
    pub started: u64,
}

/// Whether the process (its id and start time) is still the one running under that id.
fn is_running(table: &[Entry], (pid, started): (u32, u64)) -> bool {
    table.iter().any(|e| e.pid == pid && e.started == started)
}

/// FindChildProcesses, each child with its start time. The parent id a process carries is only a
/// number: Windows keeps it after the parent ended, and the id may since belong to another process.
/// So a child counts only when it started no earlier than the parent did and, where the parent's id
/// has gone to another process, before that one started; children the parent left behind are still
/// found, as the original finds them.
pub fn children(table: &[Entry], (pid, started): (u32, u64), recursive: bool) -> Vec<(u32, u64)> {
    let reused_at = table.iter().find(|e| e.pid == pid && e.started != started).map(|e| e.started);
    let mut found = Vec::new();
    for e in table.iter().filter(|e| e.parent == pid && e.pid != pid) {
        if e.started < started || reused_at.is_some_and(|reused_at| e.started >= reused_at) {
            continue;
        }
        found.push((e.pid, e.started));
        if recursive {
            found.extend(children(table, (e.pid, e.started), true));
        }
    }
    found
}

/// The processes KillProcessTree ends: the children, then the process if it is still the same one.
fn tree(table: &[Entry], process: (u32, u64)) -> Vec<u32> {
    let mut pids: Vec<u32> = children(table, process, true).into_iter().map(|(pid, _)| pid).collect();
    if is_running(table, process) {
        pids.push(process.0);
    }
    pids
}

/// KillProcessTree.
pub fn kill_tree(table: &[Entry], process: (u32, u64)) {
    for pid in tree(table, process) {
        let _ = crate::platform::terminate(pid);
    }
}

#[cfg(any(not(windows), test))]
/// A `.desktop` file's command line, its field codes dropped (none apply to a plain start).
pub fn desktop_exec(text: &str) -> Option<String> {
    let mut in_entry = false;
    for line in text.lines().map(str::trim) {
        if line.starts_with('[') {
            in_entry = line == "[Desktop Entry]";
        } else if let Some(exec) = line.strip_prefix("Exec=").filter(|_| in_entry) {
            let mut out = String::new();
            let mut chars = exec.chars();
            while let Some(c) = chars.next() {
                if c != '%' {
                    out.push(c);
                } else if chars.next() == Some('%') {
                    out.push('%');
                }
            }
            return Some(out.split_whitespace().collect::<Vec<_>>().join(" "));
        }
    }
    None
}

#[cfg(any(not(windows), test))]
/// The app id a Steam shortcut's command line starts (`steam steam://rungameid/<id>`).
fn steam_id_in(command: &str) -> Option<String> {
    let id = command.split("steam://rungameid/").nth(1)?;
    let id: String = id.chars().take_while(char::is_ascii_digit).collect();
    (!id.is_empty()).then_some(id)
}

/// On Linux: `.desktop` files and executables.
#[cfg(not(windows))]
mod proc {
    use std::path::{Path, PathBuf};
    use std::process::Command;

    pub use super::Entry;

    /// `/proc/<pid>/stat`: the name in parentheses, then the state, the parent's id and, as the
    /// 22nd field, when the process started in clock ticks since boot. A zombie is left out
    /// unless asked for.
    fn stat(pid: u32, zombies: bool) -> Option<Entry> {
        let stat = std::fs::read_to_string(format!("/proc/{pid}/stat")).ok()?;
        let (head, tail) = stat.rsplit_once(')')?;
        let name = head.split_once('(')?.1.to_owned();
        let mut fields = tail.split_whitespace();
        let state = fields.next()?;
        let parent = fields.next()?.parse().ok()?;
        let started = fields.nth(17)?.parse().ok()?;
        (zombies || state != "Z").then_some(Entry { pid, parent, name, started })
    }

    pub fn table() -> Vec<Entry> {
        crate::platform::process_ids().into_iter().filter_map(|pid| stat(pid, false)).collect()
    }

    /// The kernel keeps 15 bytes of a process's name.
    fn same_name(comm: &str, name: &str) -> bool {
        let name = name.get(..15).unwrap_or(name);
        comm.eq_ignore_ascii_case(name)
    }

    pub fn running_named(stem: &str) -> bool {
        let exe = format!("{stem}.exe");
        table().iter().any(|e| same_name(&e.name, stem) || same_name(&e.name, &exe))
    }

    /// The program of a process: its executable, or for a Wine program its Windows path
    /// (`Z:\home\...` is the Linux root).
    fn programs(pid: u32) -> Vec<PathBuf> {
        let mut out: Vec<PathBuf> = std::fs::read_link(format!("/proc/{pid}/exe")).into_iter().collect();
        let cmdline = std::fs::read(format!("/proc/{pid}/cmdline")).unwrap_or_default();
        if let Some(first) = cmdline.split(|&b| b == 0).next() {
            let first = String::from_utf8_lossy(first);
            match first.get(..2) {
                Some(drive) if drive.eq_ignore_ascii_case("z:") => out.push(first[2..].replace('\\', "/").into()),
                _ => out.push(PathBuf::from(&*first)),
            }
        }
        out
    }

    pub fn running_under(dir: &Path) -> Option<((u32, u64), String)> {
        table().into_iter().find_map(|e| {
            let program = programs(e.pid).into_iter().find(|p| p.starts_with(dir))?;
            Some(((e.pid, e.started), program.display().to_string()))
        })
    }

    /// Starts the shortcut on its own; a thread waits for it so it does not linger as a zombie.
    /// Its start time is read before that thread can reap it, while the id is surely still its own.
    pub fn start(path: &Path) -> Option<(u32, u64)> {
        let mut command = if path.extension().is_some_and(|e| e == "desktop") {
            let text = std::fs::read_to_string(path).ok()?;
            let exec = super::desktop_exec(&text)?;
            let mut command = Command::new("sh");
            command.arg("-c").arg(format!("exec {exec}"));
            let dir = text.lines().find_map(|l| l.trim().strip_prefix("Path=").map(PathBuf::from));
            if let Some(dir) = dir.filter(|d| d.is_dir()) {
                command.current_dir(dir);
            }
            command
        } else {
            let mut command = Command::new(path);
            if let Some(dir) = path.parent() {
                command.current_dir(dir);
            }
            command
        };
        crate::platform::detach(&mut command);
        let mut child = command.spawn().ok()?;
        let pid = child.id();
        let started = stat(pid, true).map(|e| e.started);
        std::thread::spawn(move || child.wait());
        Some((pid, started?))
    }

    /// A `.desktop` file (its Steam app id if it starts a Steam game) or an executable.
    pub fn shortcut(path: &Path) -> Option<Result<(), String>> {
        use std::os::unix::fs::PermissionsExt;
        if path.extension().is_some_and(|e| e == "desktop") {
            let exec = super::desktop_exec(&std::fs::read_to_string(path).ok()?)?;
            return Some(super::steam_id_in(&exec).map_or(Ok(()), Err));
        }
        let executable = std::fs::metadata(path).is_ok_and(|m| m.permissions().mode() & 0o111 != 0);
        executable.then_some(Ok(()))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    // The .url shortcut Steam makes for a game in the startup folder was passed over: only .lnk
    // files started.
    #[test]
    fn upstream_838_a_steam_url_shortcut_is_started_like_a_lnk() {
        let dir = tempfile::tempdir().unwrap();
        std::fs::write(dir.path().join("app.lnk"), [0x4C, 0, 0, 0, 1, 2]).unwrap();
        std::fs::write(
            dir.path().join("game.url"),
            "[{000214A0-0000-0000-C000-000000000046}]\r\nProp3=19,0\r\n[InternetShortcut]\r\nURL=steam://rungameid/438100\r\n",
        )
        .unwrap();
        std::fs::write(dir.path().join("notes.txt"), "hello").unwrap();
        let (files, steam) = shortcuts_in(dir.path());
        assert_eq!(files, vec![dir.path().join("app.lnk")]);
        assert_eq!(steam, vec!["438100".to_string()]);
    }

    #[test]
    fn a_steam_apps_folder_is_found_from_the_library_list() {
        let dir = tempfile::tempdir().unwrap();
        let steam = dir.path().join("Steam");
        let library = dir.path().join("Lib");
        std::fs::create_dir_all(steam.join("config")).unwrap();
        std::fs::create_dir_all(library.join("steamapps").join("common").join("VRChat")).unwrap();
        let escaped = library.display().to_string().replace('\\', "\\\\");
        std::fs::write(
            steam.join("config").join("libraryfolders.vdf"),
            format!("\"libraryfolders\"\n{{\n\t\"0\"\n\t{{\n\t\t\"path\"\t\t\"{escaped}\"\n\t}}\n}}\n"),
        )
        .unwrap();
        std::fs::write(
            library.join("steamapps").join("appmanifest_438100.acf"),
            "\"AppState\"\n{\n\t\"appid\"\t\t\"438100\"\n\t\"installdir\"\t\t\"VRChat\"\n}\n",
        )
        .unwrap();
        assert_eq!(steam_app_dir(&steam, "438100"), Some(library.join("steamapps").join("common").join("VRChat")));
        assert_eq!(steam_app_dir(&steam, "1"), None);
    }

    // VRChat was not found when Steam still listed a library it was no longer in.
    #[test]
    fn upstream_1240_a_stale_steam_library_entry_is_passed_over() {
        let dir = tempfile::tempdir().unwrap();
        let steam = dir.path().join("Steam");
        // As Steam lists them: a drive that is gone, a library that kept VRChat's manifest but not
        // its folder, and the one that has the game.
        let libraries = ["gone", "left", "games"].map(|name| dir.path().join(name));
        let entries: String = libraries
            .iter()
            .enumerate()
            .map(|(i, library)| {
                let escaped = library.display().to_string().replace('\\', "\\\\");
                format!("\t\"{i}\"\n\t{{\n\t\t\"path\"\t\t\"{escaped}\"\n\t}}\n")
            })
            .collect();
        std::fs::create_dir_all(steam.join("config")).unwrap();
        let vdf = format!("\"libraryfolders\"\n{{\n{entries}}}\n");
        std::fs::write(steam.join("config").join("libraryfolders.vdf"), vdf).unwrap();
        for library in &libraries[1..] {
            std::fs::create_dir_all(library.join("steamapps")).unwrap();
            std::fs::write(
                library.join("steamapps").join("appmanifest_438100.acf"),
                "\"AppState\"\n{\n\t\"appid\"\t\t\"438100\"\n\t\"installdir\"\t\t\"VRChat\"\n}\n",
            )
            .unwrap();
        }
        let game = libraries[2].join("steamapps").join("common").join("VRChat");
        std::fs::create_dir_all(&game).unwrap();

        assert_eq!(steam_app_dir(&steam, "438100"), Some(game));
    }

    #[test]
    fn desktop_files_give_their_command_without_field_codes() {
        let text = "[Desktop Action x]\nExec=nope\n[Desktop Entry]\nName=OBS\nExec=obs --minimize-to-tray %U 100%%\n";
        assert_eq!(desktop_exec(text).as_deref(), Some("obs --minimize-to-tray 100%"));
        assert_eq!(desktop_exec("[Desktop Entry]\nName=x\n"), None);
        assert_eq!(steam_id_in("steam steam://rungameid/1009850").as_deref(), Some("1009850"));
        assert_eq!(steam_id_in("obs"), None);
    }

    fn entry(pid: u32, parent: u32, started: u64) -> Entry {
        Entry { pid, parent, name: String::new(), started }
    }

    #[test]
    fn a_process_tree_is_followed_down() {
        let table = [entry(1, 0, 10), entry(2, 1, 11), entry(3, 2, 12), entry(4, 1, 13), entry(5, 9, 14)];
        assert_eq!(children(&table, (1, 10), false), vec![(2, 11), (4, 13)]);
        assert_eq!(children(&table, (1, 10), true), vec![(2, 11), (3, 12), (4, 13)]);
        assert_eq!(tree(&table, (1, 10)), vec![2, 3, 4, 1]);
    }

    #[test]
    fn a_process_id_given_to_another_process_is_not_followed_or_closed() {
        // The launcher started process 7 at time 100. It has ended, and the id went to a stranger
        // that started at 500 and has a child of its own (9). Process 8 is what 7 left behind;
        // process 6 names 7 as its parent but is older than it, so its parent was an earlier 7.
        let table = [entry(7, 1, 500), entry(9, 7, 501), entry(8, 7, 101), entry(6, 7, 50)];
        assert!(!is_running(&table, (7, 100)));
        assert_eq!(children(&table, (7, 100), true), vec![(8, 101)]);
        assert_eq!(tree(&table, (7, 100)), vec![8]);

        let mut started = Started(HashMap::from([("app".to_owned(), HashMap::from([(7, 100)]))]));
        started.update(&table);
        assert_eq!(started.0["app"], HashMap::from([(8, 101)]));
        // With nothing of the launcher's left, the stranger's tree is not its to follow.
        started.update(&[entry(7, 1, 500), entry(9, 7, 501)]);
        assert!(started.0.is_empty());

        // The same table read for the process that is running: it and its child, nothing older.
        assert_eq!(tree(&table, (7, 500)), vec![9, 7]);
    }

    // An app started through a script or a launcher of its own stayed open when VRChat closed: what
    // the shortcut ran had ended, and what that had started was not followed.
    #[test]
    fn upstream_577_578_what_a_started_app_started_is_what_close_on_exit_ends() {
        let mut started = Started(HashMap::from([("app.lnk".to_owned(), HashMap::from([(700, 10)]))]));
        // The shortcut's process (700) started the app and ended before the first look; the app has
        // a helper of its own, and process 900 is somebody else's.
        started.update(&[entry(701, 700, 11), entry(702, 701, 12), entry(900, 1, 13)]);
        assert_eq!(started.0["app.lnk"], HashMap::from([(701, 11), (702, 12)]));

        // The app ends too, and the helper it left starts another.
        let later = [entry(702, 701, 12), entry(703, 702, 14), entry(900, 1, 13)];
        started.update(&later);
        assert_eq!(started.0["app.lnk"], HashMap::from([(702, 12), (703, 14)]));

        let mut ended: Vec<u32> =
            started.0.values().flatten().flat_map(|(&pid, &at)| tree(&later, (pid, at))).collect();
        ended.sort_unstable();
        ended.dedup();
        assert_eq!(ended, [702, 703]);
    }

    fn open_handles() -> usize {
        #[cfg(windows)]
        {
            use windows_sys::Win32::System::Threading::{GetCurrentProcess, GetProcessHandleCount};
            let mut count = 0;
            // SAFETY: the pseudo handle of this process; the count is the call's to fill.
            assert_ne!(unsafe { GetProcessHandleCount(GetCurrentProcess(), &mut count) }, 0);
            count as usize
        }
        #[cfg(not(windows))]
        std::fs::read_dir("/proc/self/fd").unwrap().count()
    }

    // The app's handle count grew for as long as it ran: each look at whether a process had ended
    // left one open.
    #[test]
    fn upstream_603_watching_processes_leaks_no_handles() {
        let me = std::process::id();
        let before = open_handles();
        for _ in 0..1000 {
            assert!(!crate::platform::wait_for_exit(me, Duration::ZERO));
            assert!(crate::platform::process_arguments(me).is_some());
        }
        for _ in 0..10 {
            assert!(!proc::table().is_empty());
        }
        // The other tests of this process open some of their own meanwhile, far fewer than the
        // thousands a leak would leave.
        let after = open_handles();
        assert!(after < before + 700, "{before} handles before, {after} after");
    }

    // The launcher is something to turn on, and an app left open when VRChat closed is not started a
    // second time when VRChat comes back.
    #[cfg(target_os = "linux")]
    #[tokio::test]
    async fn upstream_544_the_launcher_is_off_until_enabled_and_starts_a_running_app_once() {
        use crate::platform::tests::in_child;
        let dir = tempfile::tempdir().unwrap();
        let test =
            concat!(module_path!(), "::upstream_544_the_launcher_is_off_until_enabled_and_starts_a_running_app_once");
        if !in_child(test, &[("XDG_STATE_HOME", dir.path().as_os_str())]) {
            return;
        }
        let state = std::path::PathBuf::from(std::env::var_os("XDG_STATE_HOME").unwrap());
        let (root, _, _) = folders();
        assert!(root.starts_with(&state));
        // Each start writes its process id, which the sleep then keeps.
        let starts = state.join("starts");
        let exec = format!("[Desktop Entry]\nExec=sh -c \"echo $$ >> {}; exec sleep 30\"\n", starts.display());
        std::fs::write(root.join("app.desktop"), exec).unwrap();
        let pids = || -> Vec<u32> {
            std::fs::read_to_string(&starts).unwrap_or_default().lines().filter_map(|l| l.parse().ok()).collect()
        };

        let (game, status) = watch::channel(GameStatus::default());
        tokio::spawn(run(status));
        // Past the launcher's first look, which takes a running VRChat as started before the agent.
        tokio::time::sleep(Duration::from_millis(3500)).await;
        let vrchat = async |running: bool| {
            game.send_replace(GameStatus { running, ..GameStatus::default() });
            tokio::time::sleep(Duration::from_secs(1)).await;
        };
        vrchat(true).await;
        let while_off = pids();
        vrchat(false).await;

        Settings { app_launcher_enabled: true, ..Settings::default() }.apply().unwrap();
        vrchat(true).await;
        let first = pids();
        vrchat(false).await;
        vrchat(true).await;
        let again = pids();
        for &pid in &again {
            let _ = crate::platform::terminate(pid);
        }

        assert!(while_off.is_empty(), "{while_off:?}");
        assert_eq!(first.len(), 1, "{first:?}");
        assert_eq!(again, first);
    }

    // A Microsoft Store (APPX) app in the startup folder, such as VRCFaceTracking, stayed open when
    // VRChat closed. Windows activates such an app itself, so it is no child of what the launcher ran.
    #[cfg(windows)]
    #[test]
    fn upstream_1360_a_store_app_a_shortcut_started_is_among_what_close_on_exit_ends() {
        let target = r"::{4234D49B-0245-4DF3-B780-3893943456E1}\Example_123!App";
        assert_eq!(packaged_id(target), Some("Example_123!App"));
        assert_eq!(packaged_id(r"C:\apps\Example_123!App"), None);
        let table = [Entry { pid: 5000, parent: 900, name: "Example.exe".into(), started: 11 }];
        let process = activated_process(5000, 11, 10, 12).unwrap();
        let mut started = Started(HashMap::from([("Example.lnk".to_owned(), HashMap::from([process]))]));
        started.update(&table);
        assert_eq!(started.0["Example.lnk"].get(&5000), Some(&11));
        assert_eq!(activated_process(5000, 9, 10, 12), None);
        assert_eq!(activated_process(5000, 13, 10, 12), None);
        assert_eq!(activated_process(5000, 0, 10, 12), None);
    }

    #[cfg(unix)]
    #[test]
    fn linux_shortcuts_are_desktop_files_and_programs() {
        use std::os::unix::fs::PermissionsExt;
        let dir = tempfile::tempdir().unwrap();
        std::fs::write(dir.path().join("a.desktop"), "[Desktop Entry]\nExec=true\n").unwrap();
        std::fs::write(dir.path().join("game.desktop"), "[Desktop Entry]\nExec=steam steam://rungameid/42\n").unwrap();
        let script = dir.path().join("run.sh");
        std::fs::write(&script, "#!/bin/sh\n").unwrap();
        std::fs::set_permissions(&script, std::fs::Permissions::from_mode(0o755)).unwrap();
        std::fs::write(dir.path().join("notes.txt"), "hello").unwrap();
        let (files, steam) = shortcuts_in(dir.path());
        assert_eq!(files, vec![dir.path().join("a.desktop"), script]);
        assert_eq!(steam, vec!["42".to_string()]);
    }

    // Users wanted their helper apps started along with VRChat, and those that belong to VR, such as
    // face tracking, left alone in desktop mode.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_541_1440_1383_vr_and_desktop_games_start_their_own_folders_apps() {
        use crate::platform::tests::in_child;
        let dir = tempfile::tempdir().unwrap();
        let test =
            concat!(module_path!(), "::upstream_541_1440_1383_vr_and_desktop_games_start_their_own_folders_apps");
        // The startup folder is under the agent's data folder, which the environment names.
        if !in_child(test, &[("XDG_STATE_HOME", dir.path().as_os_str())]) {
            return;
        }
        let state = std::path::PathBuf::from(std::env::var_os("XDG_STATE_HOME").unwrap());
        let (root, desktop, vr) = folders();
        assert!(root.starts_with(&state));
        for (folder, name) in [(&root, "always"), (&desktop, "flat"), (&vr, "headset")] {
            let exec = format!("[Desktop Entry]\nExec=touch {}\n", state.join(name).display());
            std::fs::write(folder.join(format!("vrcxd-test-{name}.desktop")), exec).unwrap();
        }
        let ran = |name: &str| state.join(name).exists();
        let wait_for = |names: [&str; 2]| {
            for _ in 0..100 {
                if names.iter().all(|n| ran(n)) {
                    break;
                }
                std::thread::sleep(Duration::from_millis(50));
            }
            // Long enough for a shortcut wrongly started with them to have run too.
            std::thread::sleep(Duration::from_millis(500));
        };

        let settings = Settings::default();
        assert!(launch(&Arc::default(), &settings, false));
        wait_for(["always", "flat"]);
        assert!(ran("always") && ran("flat") && !ran("headset"), "desktop mode");

        for name in ["always", "flat"] {
            std::fs::remove_file(state.join(name)).unwrap();
        }
        assert!(launch(&Arc::default(), &settings, true));
        wait_for(["always", "headset"]);
        assert!(ran("always") && ran("headset") && !ran("flat"), "VR");
    }

    #[test]
    fn a_steamvr_that_follows_the_game_starts_the_vr_apps_of_a_vr_game_only() {
        let now = Instant::now();
        let vr = GameStatus { running: true, steamvr_running: true, ..GameStatus::default() };
        let until = Some(now + VR_MAY_FOLLOW);
        assert!(vr_came_late(until, vr, false, now));
        assert!(!vr_came_late(until, vr, true, now), "desktop mode");
        assert!(!vr_came_late(until, GameStatus { steamvr_running: false, ..vr }, false, now));
        assert!(!vr_came_late(until, GameStatus { running: false, ..vr }, false, now));
        assert!(!vr_came_late(until, vr, false, now + VR_MAY_FOLLOW * 2), "SteamVR started for something else");
        assert!(!vr_came_late(None, vr, false, now), "started with the game");
    }

    // Streaming VRChat to a headset from its own game page did not start the VR folder's apps:
    // SteamVR was not up yet when VRChat was seen.
    #[cfg(target_os = "linux")]
    #[tokio::test]
    async fn upstream_1958_the_vr_apps_start_when_steamvr_comes_up_after_vrchat() {
        use crate::platform::tests::in_child;
        let dir = tempfile::tempdir().unwrap();
        let test = concat!(module_path!(), "::upstream_1958_the_vr_apps_start_when_steamvr_comes_up_after_vrchat");
        if !in_child(test, &[("XDG_STATE_HOME", dir.path().as_os_str())]) {
            return;
        }
        let state = std::path::PathBuf::from(std::env::var_os("XDG_STATE_HOME").unwrap());
        let (root, _, vr) = folders();
        for (folder, name) in [(&root, "always"), (&vr, "headset")] {
            let exec =
                format!("[Desktop Entry]\nExec=sh -c \"echo x >> {}; exec sleep 30\"\n", state.join(name).display());
            std::fs::write(folder.join(format!("vrcxd-test-{name}.desktop")), exec).unwrap();
        }
        let starts = |name: &str| std::fs::read_to_string(state.join(name)).unwrap_or_default().lines().count();
        // Close on exit is on: the apps started with the game must not be closed by the late start.
        let settings = Settings { app_launcher_enabled: true, app_launcher_kill_on_exit: true, ..Settings::default() };
        settings.apply().unwrap();
        let (game, status) = watch::channel(GameStatus::default());
        tokio::spawn(run(status));
        tokio::time::sleep(Duration::from_millis(3500)).await;

        let vrchat = GameStatus { running: true, ..GameStatus::default() };
        game.send_replace(vrchat);
        tokio::time::sleep(Duration::from_secs(1)).await;
        let before = (starts("always"), starts("headset"));
        game.send_replace(GameStatus { steamvr_running: true, ..vrchat });
        tokio::time::sleep(Duration::from_secs(2)).await;
        let after = (starts("always"), starts("headset"));
        game.send_replace(GameStatus::default());
        tokio::time::sleep(Duration::from_secs(1)).await;

        assert_eq!(before, (1, 0));
        assert_eq!(after, (1, 1), "each once");
    }

    #[cfg(windows)]
    #[test]
    fn windows_processes_are_found_and_ended() {
        let me = std::process::id();
        assert!(proc::table().iter().any(|e| e.pid == me && e.started != 0), "this process with its start time");
        let exe = std::env::current_exe().unwrap();
        let dir = exe.parent().unwrap();
        let (_, path) = proc::running_under(dir).expect("this test's own program");
        assert!(path.to_lowercase().starts_with(&dir.display().to_string().to_lowercase()));

        let mut child = std::process::Command::new("ping")
            .args(["-n", "30", "127.0.0.1"])
            .stdout(std::process::Stdio::null())
            .spawn()
            .unwrap();
        let pid = child.id();
        assert!(!crate::platform::wait_for_exit(pid, Duration::ZERO));
        let started = proc::table().into_iter().find(|e| e.pid == pid).unwrap().started;
        // Another start time is another process: nothing is closed.
        kill_tree(&proc::table(), (pid, started + 1));
        assert!(!crate::platform::wait_for_exit(pid, Duration::from_millis(500)));
        kill_tree(&proc::table(), (pid, started));
        assert!(crate::platform::wait_for_exit(pid, Duration::from_secs(5)));
        let _ = child.wait();
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn started_programs_are_found_in_the_process_table() {
        let me = std::process::id();
        let table = proc::table();
        let parent = table.iter().find(|e| e.pid == me).map(|e| e.parent).unwrap();
        let parent = table.iter().find(|e| e.pid == parent).map(|e| (e.pid, e.started)).unwrap();
        assert!(children(&table, parent, false).iter().any(|&(pid, _)| pid == me));
        let dir = tempfile::tempdir().unwrap();
        let desktop = dir.path().join("sleep.desktop");
        std::fs::write(&desktop, "[Desktop Entry]\nExec=sleep 30\n").unwrap();
        let (pid, started) = proc::start(&desktop).unwrap();
        std::thread::sleep(Duration::from_millis(200));
        assert!(proc::table().iter().any(|e| e.pid == pid && e.started == started && e.name == "sleep"));
        // Another start time is another process: nothing is closed.
        kill_tree(&proc::table(), (pid, started + 1));
        assert!(!crate::platform::wait_for_exit(pid, Duration::from_millis(500)));
        kill_tree(&proc::table(), (pid, started));
        assert!(crate::platform::wait_for_exit(pid, Duration::from_secs(5)));
    }

    // One shortcut that could not start kept every one after it from starting.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_622_a_shortcut_that_cannot_start_does_not_stop_the_others() {
        use crate::platform::tests::in_child;
        use std::os::unix::fs::PermissionsExt;
        let dir = tempfile::tempdir().unwrap();
        let test = concat!(module_path!(), "::upstream_622_a_shortcut_that_cannot_start_does_not_stop_the_others");
        if !in_child(test, &[("XDG_STATE_HOME", dir.path().as_os_str())]) {
            return;
        }
        let state = std::path::PathBuf::from(std::env::var_os("XDG_STATE_HOME").unwrap());
        let (root, _, _) = folders();
        // First in the folder, and a program whose interpreter is gone.
        let broken = root.join("a-broken");
        std::fs::write(&broken, "#!/vrcxd-test/nothing\n").unwrap();
        std::fs::set_permissions(&broken, std::fs::Permissions::from_mode(0o755)).unwrap();
        let ran = state.join("ran");
        std::fs::write(root.join("b.desktop"), format!("[Desktop Entry]\nExec=touch {}\n", ran.display())).unwrap();
        assert_eq!(shortcuts_in(&root).0.first(), Some(&broken));

        assert!(launch(&Arc::default(), &Settings::default(), false));

        for _ in 0..100 {
            if ran.exists() {
                break;
            }
            std::thread::sleep(Duration::from_millis(50));
        }
        assert!(ran.exists());
    }

    // Closing the app closed the programs it had started, with "close on exit" off.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_648_started_apps_stay_open_when_close_on_exit_is_off() {
        use crate::platform::tests::in_child;
        let dir = tempfile::tempdir().unwrap();
        let test = concat!(module_path!(), "::upstream_648_started_apps_stay_open_when_close_on_exit_is_off");
        if !in_child(test, &[("XDG_STATE_HOME", dir.path().as_os_str())]) {
            return;
        }
        let (root, _, _) = folders();
        std::fs::write(root.join("app.desktop"), "[Desktop Entry]\nExec=sleep 30\n").unwrap();
        let settings = Settings::default();
        assert!(!settings.app_launcher_kill_on_exit);
        let started = Arc::new(Mutex::new(Started::default()));
        assert!(launch(&started, &settings, false));
        let pid = *started.lock().unwrap().0.values().next().expect("started").keys().next().unwrap();

        // VRChat closes, then the agent does.
        started.lock().unwrap().refresh(settings.app_launcher_kill_on_exit);
        drop(started);

        let ended = crate::platform::wait_for_exit(pid, Duration::from_millis(500));
        let _ = crate::platform::terminate(pid);
        assert!(!ended);
    }
}
