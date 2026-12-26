//! What differs between Windows and Linux: processes, file locks, the registry, named pipes,
//! opening links, and starting at login.

use std::io;
use std::path::{Path, PathBuf};
use std::process::Command;

pub use imp::*;

/// Where the agent keeps its logs and lock file.
pub fn data_dir() -> PathBuf {
    let env = |n: &str| std::env::var_os(n).filter(|v| !v.is_empty()).map(PathBuf::from);
    if cfg!(windows) {
        env("LOCALAPPDATA").unwrap_or_else(|| PathBuf::from(".")).join("VRCXD")
    } else {
        env("XDG_STATE_HOME")
            .or_else(|| env("HOME").map(|h| h.join(".local/state")))
            .unwrap_or_else(|| PathBuf::from("."))
            .join("vrcxd")
    }
}

fn current_exe() -> io::Result<PathBuf> {
    std::env::current_exe().map(|p| std::path::absolute(&p).unwrap_or(p))
}

#[cfg(windows)]
mod imp {
    use std::ffi::OsStr;
    use std::os::windows::ffi::OsStrExt;
    use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
    use std::os::windows::process::CommandExt;

    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    use tokio::net::windows::named_pipe::ClientOptions;
    use windows_sys::Win32::Foundation::{
        CloseHandle, ERROR_PIPE_BUSY, GENERIC_READ, GENERIC_WRITE, INVALID_HANDLE_VALUE, WAIT_TIMEOUT,
    };
    use windows_sys::Win32::Storage::FileSystem::{CreateFileW, FILE_ATTRIBUTE_NORMAL, OPEN_EXISTING};
    use windows_sys::Win32::System::Console::{ATTACH_PARENT_PROCESS, AttachConsole};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS,
    };
    use windows_sys::Win32::System::Registry::{
        HKEY, HKEY_CLASSES_ROOT, HKEY_CURRENT_USER, REG_SZ, RRF_RT_REG_EXPAND_SZ, RRF_RT_REG_SZ, RegDeleteKeyValueW,
        RegDeleteTreeW, RegGetValueW, RegSetKeyValueW,
    };
    use windows_sys::Win32::System::Threading::{
        CREATE_NEW_PROCESS_GROUP, DETACHED_PROCESS, INFINITE, OpenProcess, PROCESS_ACCESS_RIGHTS, PROCESS_SYNCHRONIZE,
        PROCESS_TERMINATE, TerminateProcess, WaitForSingleObject,
    };
    use windows_sys::Win32::System::WindowsProgramming::GetUserNameW;
    use windows_sys::Win32::UI::Shell::ShellExecuteW;
    use windows_sys::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;

    use super::*;

    pub const GAME_URL_PIPE: &str = r"\\.\pipe\VRChatURLLaunchPipe";

    /// A string as the NUL-terminated UTF-16 the Windows API takes.
    pub fn wide(s: impl AsRef<OsStr>) -> Vec<u16> {
        s.as_ref().encode_wide().chain(Some(0)).collect()
    }

    /// The string at a NUL-terminated UTF-16 pointer the Windows API gave.
    ///
    /// # Safety
    /// `text` must point at UTF-16 that ends with a NUL.
    unsafe fn from_wide(text: *const u16) -> String {
        // SAFETY: the caller's; the string is read up to its NUL and no further.
        unsafe {
            let len = (0..).take_while(|&i| *text.add(i) != 0).count();
            String::from_utf16_lossy(std::slice::from_raw_parts(text, len))
        }
    }

    /// One row of the process list: the process's id, its parent's and its executable's name.
    pub struct Process {
        pub pid: u32,
        pub parent: u32,
        pub name: String,
    }

    /// Every running process, from one Toolhelp snapshot. No process is opened for it, so the game
    /// monitor can afford it on every poll; what needs a handle is for the caller to add.
    pub fn processes() -> Vec<Process> {
        let mut out = Vec::new();
        // SAFETY: a snapshot handle is closed below; entry is sized as the API asks.
        unsafe {
            let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if snap == INVALID_HANDLE_VALUE {
                return out;
            }
            let mut entry: PROCESSENTRY32W = std::mem::zeroed();
            entry.dwSize = size_of::<PROCESSENTRY32W>() as u32;
            let mut ok = Process32FirstW(snap, &mut entry);
            while ok != 0 {
                let len = entry.szExeFile.iter().position(|&c| c == 0).unwrap_or(entry.szExeFile.len());
                out.push(Process {
                    pid: entry.th32ProcessID,
                    parent: entry.th32ParentProcessID,
                    name: String::from_utf16_lossy(&entry.szExeFile[..len]),
                });
                ok = Process32NextW(snap, &mut entry);
            }
            CloseHandle(snap);
        }
        out
    }

    /// The id and executable name of every running process.
    pub fn process_names() -> Vec<(u32, String)> {
        processes().into_iter().map(|p| (p.pid, p.name)).collect()
    }

    /// The process ids of every process with this executable name.
    pub fn processes_named(name: &str) -> Vec<u32> {
        processes().into_iter().filter(|p| p.name.eq_ignore_ascii_case(name)).map(|p| p.pid).collect()
    }

    /// The process opened with these rights, closed when the handle is dropped; None when it
    /// cannot be opened (it is gone, or protected).
    pub fn open_process(access: PROCESS_ACCESS_RIGHTS, pid: u32) -> Option<OwnedHandle> {
        // SAFETY: no pointers; a handle OpenProcess returns is open and the caller's to close.
        let process = unsafe { OpenProcess(access, 0, pid) };
        // SAFETY: checked to be a handle, and owned by nothing else.
        (!process.is_null()).then(|| unsafe { OwnedHandle::from_raw_handle(process) })
    }

    pub fn terminate(pid: u32) -> io::Result<()> {
        let process = open_process(PROCESS_TERMINATE, pid).ok_or_else(io::Error::last_os_error)?;
        // SAFETY: an open handle with PROCESS_TERMINATE.
        if unsafe { TerminateProcess(process.as_raw_handle(), 1) } == 0 {
            Err(io::Error::last_os_error())
        } else {
            Ok(())
        }
    }

    /// The arguments a process was started with, its executable first. Reads the command line
    /// with NtQueryInformationProcess, which needs only PROCESS_QUERY_LIMITED_INFORMATION and so
    /// works on the anti-cheat protected VRChat, and splits it as Windows programs do.
    pub fn process_arguments(pid: u32) -> Option<Vec<String>> {
        use windows_sys::Wdk::System::Threading::{NtQueryInformationProcess, ProcessCommandLineInformation};
        use windows_sys::Win32::Foundation::{LocalFree, UNICODE_STRING};
        use windows_sys::Win32::System::Threading::PROCESS_QUERY_LIMITED_INFORMATION;
        use windows_sys::Win32::UI::Shell::CommandLineToArgvW;
        let handle = open_process(PROCESS_QUERY_LIMITED_INFORMATION, pid)?;
        let process = handle.as_raw_handle();
        // SAFETY: the handle is open until `handle` drops; the buffer is as large as the first call
        // said and aligned for the UNICODE_STRING it starts with; argv is freed with LocalFree.
        unsafe {
            let mut len = 0u32;
            NtQueryInformationProcess(process, ProcessCommandLineInformation, std::ptr::null_mut(), 0, &mut len);
            let mut line = None;
            if len as usize >= size_of::<UNICODE_STRING>() {
                let mut buffer = vec![0u64; (len as usize).div_ceil(8)];
                if NtQueryInformationProcess(
                    process,
                    ProcessCommandLineInformation,
                    buffer.as_mut_ptr().cast(),
                    len,
                    &mut len,
                ) == 0
                {
                    let text = &*buffer.as_ptr().cast::<UNICODE_STRING>();
                    if !text.Buffer.is_null() && text.Length > 0 {
                        let chars = std::slice::from_raw_parts(text.Buffer, usize::from(text.Length) / 2);
                        line = Some(chars.iter().copied().chain(Some(0)).collect::<Vec<u16>>());
                    }
                }
            }
            drop(handle);
            let line = line?;
            let mut count = 0i32;
            let argv = CommandLineToArgvW(line.as_ptr(), &mut count);
            if argv.is_null() {
                return None;
            }
            let args = (0..usize::try_from(count).unwrap_or(0)).map(|i| from_wide(*argv.add(i))).collect();
            LocalFree(argv.cast());
            Some(args)
        }
    }

    /// Waits for the process to end, at most `timeout`; whether it ended (or was not there).
    pub fn wait_for_exit(pid: u32, timeout: std::time::Duration) -> bool {
        let Some(process) = open_process(PROCESS_SYNCHRONIZE, pid) else { return true };
        let timeout = u32::try_from(timeout.as_millis()).unwrap_or(INFINITE - 1);
        // SAFETY: an open handle with PROCESS_SYNCHRONIZE.
        unsafe { WaitForSingleObject(process.as_raw_handle(), timeout) != WAIT_TIMEOUT }
    }

    /// Whether the file opens with no sharing at all: true once whatever wrote it (VRChat) closed it.
    pub fn is_file_unlocked(path: &Path) -> bool {
        let name = wide(path);
        // SAFETY: name is NUL-terminated; the handle is closed.
        unsafe {
            let h = CreateFileW(
                name.as_ptr(),
                GENERIC_READ | GENERIC_WRITE,
                0,
                std::ptr::null(),
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                std::ptr::null_mut(),
            );
            if h == INVALID_HANDLE_VALUE {
                return false;
            }
            CloseHandle(h);
            true
        }
    }

    fn reg_string(root: HKEY, key: &str, value: Option<&str>) -> Option<String> {
        let key = wide(key);
        let value = value.map(wide);
        let value_ptr = value.as_ref().map_or(std::ptr::null(), |v| v.as_ptr());
        let mut size = 0u32;
        let flags = RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ;
        // SAFETY: sizes come from the first call; the buffer is that large.
        unsafe {
            if RegGetValueW(root, key.as_ptr(), value_ptr, flags, std::ptr::null_mut(), std::ptr::null_mut(), &mut size)
                != 0
            {
                return None;
            }
            let mut buf = vec![0u16; (size as usize).div_ceil(2)];
            if RegGetValueW(
                root,
                key.as_ptr(),
                value_ptr,
                flags,
                std::ptr::null_mut(),
                buf.as_mut_ptr().cast(),
                &mut size,
            ) != 0
            {
                return None;
            }
            let len = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
            Some(String::from_utf16_lossy(&buf[..len]))
        }
    }

    fn reg_set(key: &str, value: Option<&str>, data: &str) -> io::Result<()> {
        let key = wide(key);
        let value = value.map(wide);
        let data = wide(data);
        // SAFETY: every string is NUL-terminated; the size is in bytes and includes the NUL.
        let status = unsafe {
            RegSetKeyValueW(
                HKEY_CURRENT_USER,
                key.as_ptr(),
                value.as_ref().map_or(std::ptr::null(), |v| v.as_ptr()),
                REG_SZ,
                data.as_ptr().cast(),
                (data.len() * 2) as u32,
            )
        };
        if status == 0 { Ok(()) } else { Err(io::Error::from_raw_os_error(status as i32)) }
    }

    /// The command a URL scheme opens with (`HKEY_CLASSES_ROOT\<scheme>\shell\open\command`).
    pub fn url_handler_command(scheme: &str) -> Option<String> {
        reg_string(HKEY_CLASSES_ROOT, &format!(r"{scheme}\shell\open\command"), None)
    }

    /// Lets a started program outlive the agent without a console of its own.
    pub fn detach(command: &mut Command) {
        command.creation_flags(DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP);
    }

    /// Writes `request` to a named pipe and reads a one-byte answer.
    pub async fn pipe_request(name: &str, request: &[u8]) -> io::Result<u8> {
        let mut pipe = loop {
            match ClientOptions::new().open(name) {
                Ok(pipe) => break pipe,
                Err(e) if e.raw_os_error() == Some(ERROR_PIPE_BUSY as i32) => {
                    tokio::time::sleep(std::time::Duration::from_millis(50)).await;
                }
                Err(e) => return Err(e),
            }
        };
        pipe.write_all(request).await?;
        let mut answer = [0u8; 1];
        pipe.read_exact(&mut answer).await?;
        Ok(answer[0])
    }

    pub fn open_url(url: &str) -> io::Result<()> {
        let (verb, target) = (wide("open"), wide(url));
        // SAFETY: both strings are NUL-terminated.
        let result = unsafe {
            ShellExecuteW(
                std::ptr::null_mut(),
                verb.as_ptr(),
                target.as_ptr(),
                std::ptr::null(),
                std::ptr::null(),
                SW_SHOWNORMAL,
            )
        };
        // ShellExecute reports success as a value above 32.
        if result as usize > 32 { Ok(()) } else { Err(io::Error::other(format!("could not open {url}"))) }
    }

    /// The original's IPC pipe name: `vrcx-ipc-<n>`, n the sum of the user name's UTF-16 code units.
    pub fn ipc_pipe_name() -> String {
        // For tests: a pipe name that is not the user's own.
        if let Some(name) = std::env::var("VRCXD_IPC_PIPE").ok().filter(|n| !n.is_empty()) {
            return name;
        }
        let mut buf = [0u16; 257];
        let mut len = buf.len() as u32;
        // SAFETY: len is the buffer's size in characters.
        let user: Vec<u16> = if unsafe { GetUserNameW(buf.as_mut_ptr(), &mut len) } != 0 {
            buf[..len.saturating_sub(1) as usize].to_vec()
        } else {
            std::env::var("USERNAME").unwrap_or_default().encode_utf16().collect()
        };
        let sum: u64 = user.iter().map(|&c| u64::from(c)).sum();
        format!(r"\\.\pipe\vrcx-ipc-{sum}")
    }

    /// Writes to the console the agent was started from, if any; whether there is one.
    pub fn attach_console() -> bool {
        use windows_sys::Win32::System::Console::{GetStdHandle, STD_ERROR_HANDLE};
        // SAFETY: no arguments to get wrong. A process that already has a console (a debug build,
        // or output redirected by its parent) keeps it; started at login it has none.
        unsafe {
            AttachConsole(ATTACH_PARENT_PROCESS);
            let err = GetStdHandle(STD_ERROR_HANDLE);
            !err.is_null() && err != INVALID_HANDLE_VALUE
        }
    }

    /// The user's Pictures folder (the known folder, wherever it was moved).
    pub fn pictures_dir() -> Option<PathBuf> {
        use windows_sys::Win32::System::Com::CoTaskMemFree;
        use windows_sys::Win32::UI::Shell::{FOLDERID_Pictures, KF_FLAG_DEFAULT, SHGetKnownFolderPath};
        let mut raw: *mut u16 = std::ptr::null_mut();
        // SAFETY: the returned string is freed with CoTaskMemFree, as the API asks.
        unsafe {
            let ok =
                SHGetKnownFolderPath(&FOLDERID_Pictures, KF_FLAG_DEFAULT as u32, std::ptr::null_mut(), &mut raw) == 0;
            let path = ok.then(|| PathBuf::from(from_wide(raw)));
            CoTaskMemFree(raw.cast());
            path
        }
    }

    /// Steam's install folder (`HKLM\SOFTWARE\WOW6432Node\Valve\Steam\InstallPath`).
    pub fn steam_install_dir() -> Option<PathBuf> {
        use windows_sys::Win32::System::Registry::HKEY_LOCAL_MACHINE;
        reg_string(HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", Some("InstallPath"))
            .map(PathBuf::from)
            .or_else(|| std::env::var_os("ProgramFiles(x86)").map(|p| PathBuf::from(p).join("Steam")))
            .filter(|p| p.is_dir())
    }

    /// Opens a folder in Explorer, with `item` selected when given.
    pub fn open_folder(folder: &Path, item: Option<&Path>) -> io::Result<()> {
        let mut explorer = Command::new("explorer.exe");
        match item {
            Some(item) => explorer.raw_arg(format!("/select,\"{}\"", item.display())),
            None => explorer.arg(folder),
        };
        // Explorer exits with 1 even when it opened the window.
        explorer.spawn().map(drop)
    }

    const RUN_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
    const RUN_VALUE: &str = "VRCXD Agent";
    const SCHEME_KEY: &str = r"Software\Classes\vrcx";

    /// Starts the agent at login (the current user's Run key) and makes it open `vrcx://` links.
    pub fn install() -> io::Result<Vec<String>> {
        let exe = current_exe()?.display().to_string();
        reg_set(RUN_KEY, Some(RUN_VALUE), &format!("\"{exe}\" run"))?;
        reg_set(SCHEME_KEY, None, "URL:vrcx")?;
        reg_set(SCHEME_KEY, Some("URL Protocol"), "")?;
        reg_set(&format!(r"{SCHEME_KEY}\DefaultIcon"), None, &format!("\"{exe}\",0"))?;
        reg_set(&format!(r"{SCHEME_KEY}\shell\open\command"), None, &format!("\"{exe}\" open-url \"%1\""))?;
        Ok(vec![
            format!(r"HKCU\{RUN_KEY}\{RUN_VALUE}: starts the agent at login"),
            format!(r"HKCU\{SCHEME_KEY}: vrcx:// links open the web client's launch page"),
        ])
    }

    pub fn uninstall() -> io::Result<Vec<String>> {
        let (run, value, scheme) = (wide(RUN_KEY), wide(RUN_VALUE), wide(SCHEME_KEY));
        // SAFETY: NUL-terminated names; a key or value that is not there is fine.
        unsafe {
            RegDeleteKeyValueW(HKEY_CURRENT_USER, run.as_ptr(), value.as_ptr());
            RegDeleteTreeW(HKEY_CURRENT_USER, scheme.as_ptr());
            let _ = windows_sys::Win32::System::Registry::RegDeleteKeyW(HKEY_CURRENT_USER, scheme.as_ptr());
        }
        Ok(vec![format!(r"removed HKCU\{RUN_KEY}\{RUN_VALUE} and HKCU\{SCHEME_KEY}")])
    }

    /// Whether the login entry points at this executable.
    pub fn installed() -> bool {
        reg_string(HKEY_CURRENT_USER, RUN_KEY, Some(RUN_VALUE)).is_some()
    }
}

#[cfg(not(windows))]
mod imp {
    use super::*;

    /// The id of every process: `/proc`'s numbered folders.
    pub fn process_ids() -> Vec<u32> {
        let Ok(dir) = std::fs::read_dir("/proc") else { return Vec::new() };
        dir.filter_map(Result::ok).filter_map(|e| e.file_name().to_str()?.parse().ok()).collect()
    }

    /// The id and name of every running process (`/proc/<pid>/comm`, which the kernel cuts at 15 bytes).
    pub fn process_names() -> Vec<(u32, String)> {
        process_ids()
            .into_iter()
            .filter_map(|pid| Some((pid, std::fs::read_to_string(format!("/proc/{pid}/comm")).ok()?.trim().to_owned())))
            .collect()
    }

    /// The process ids of every process with this name (`/proc/<pid>/comm`; Proton's VRChat shows
    /// as VRChat.exe there).
    pub fn processes_named(name: &str) -> Vec<u32> {
        process_ids()
            .into_iter()
            .filter(|pid| {
                std::fs::read_to_string(format!("/proc/{pid}/comm")).is_ok_and(|c| c.trim().eq_ignore_ascii_case(name))
            })
            .collect()
    }

    pub fn terminate(pid: u32) -> io::Result<()> {
        let status = Command::new("kill").arg("-TERM").arg(pid.to_string()).status()?;
        if status.success() { Ok(()) } else { Err(io::Error::other(format!("kill exited with {status}"))) }
    }

    /// The arguments a process was started with (`/proc/<pid>/cmdline`; under Proton, the game's
    /// Windows command line), its executable first.
    pub fn process_arguments(pid: u32) -> Option<Vec<String>> {
        let bytes = std::fs::read(format!("/proc/{pid}/cmdline")).ok()?;
        let args: Vec<String> = bytes
            .split(|&b| b == 0)
            .filter(|a| !a.is_empty())
            .map(|a| String::from_utf8_lossy(a).into_owned())
            .collect();
        (!args.is_empty()).then_some(args)
    }

    /// Waits for the process to end, at most `timeout`, checking every second; whether it ended.
    pub fn wait_for_exit(pid: u32, timeout: std::time::Duration) -> bool {
        let until = std::time::Instant::now() + timeout;
        while Path::new(&format!("/proc/{pid}")).exists() {
            if std::time::Instant::now() >= until {
                return false;
            }
            std::thread::sleep(std::time::Duration::from_secs(1).min(timeout));
        }
        true
    }

    /// Whether no Wine program has the file open: neither VRChat nor the wineserver, which holds
    /// every file its programs do. What cannot be looked into counts as having it open.
    pub fn is_file_unlocked(path: &Path) -> bool {
        let servers = processes_named("wineserver");
        if servers.is_empty() {
            return processes_named(crate::game::GAME_PROCESS).is_empty();
        }
        servers
            .into_iter()
            .chain(processes_named(crate::game::GAME_PROCESS))
            .all(|pid| has_open(pid, path) == Some(false))
    }

    /// Whether the process has the file open, by device and inode: the path it shows as may be
    /// another one inside Steam's container. `None` when that cannot be read.
    pub fn has_open(pid: u32, path: &Path) -> Option<bool> {
        use std::os::unix::fs::MetadataExt;
        let file = std::fs::metadata(path).ok()?;
        let same = |fd: std::fs::DirEntry| {
            std::fs::metadata(fd.path()).is_ok_and(|open| (open.dev(), open.ino()) == (file.dev(), file.ino()))
        };
        Some(std::fs::read_dir(format!("/proc/{pid}/fd")).ok()?.filter_map(Result::ok).any(same))
    }

    pub fn url_handler_command(_scheme: &str) -> Option<String> {
        None
    }

    /// A process group of its own, so a Ctrl+C that stops the agent in a terminal does not also
    /// stop what it started.
    pub fn detach(command: &mut Command) {
        std::os::unix::process::CommandExt::process_group(command, 0);
    }

    pub fn open_url(url: &str) -> io::Result<()> {
        Command::new("xdg-open").arg(url).spawn().map(drop)
    }

    pub fn attach_console() -> bool {
        true
    }

    pub fn pictures_dir() -> Option<PathBuf> {
        let out = Command::new("xdg-user-dir").arg("PICTURES").output().ok();
        out.and_then(|o| String::from_utf8(o.stdout).ok())
            .map(|s| PathBuf::from(s.trim()))
            .filter(|p| p.is_dir())
            .or_else(|| std::env::var_os("HOME").map(|h| PathBuf::from(h).join("Pictures")))
    }

    /// Steam's folder, as the original's `AppApiElectron` finds it: the first of the native, the
    /// Flatpak and the `~/.steam/steam` folder that has a library list, as a folder Steam is not in
    /// may exist beside the one it is in (Debian keeps it in `~/.steam/debian-installation`, which
    /// `~/.steam/steam` links to). With a list in none, the first folder there is.
    pub fn steam_install_dir() -> Option<PathBuf> {
        let home = PathBuf::from(std::env::var_os("HOME")?);
        let folders = [".local/share/Steam", ".var/app/com.valvesoftware.Steam/.local/share/Steam", ".steam/steam"]
            .map(|folder| home.join(folder));
        let listed = folders.iter().find(|p| p.join("config/libraryfolders.vdf").is_file());
        listed.or_else(|| folders.iter().find(|p| p.is_dir())).cloned()
    }

    /// Opens the folder (file managers differ in selecting an item, so the folder is opened).
    pub fn open_folder(folder: &Path, item: Option<&Path>) -> io::Result<()> {
        let dir = item.and_then(|i| if i.is_dir() { Some(i) } else { i.parent() }).unwrap_or(folder);
        Command::new("xdg-open").arg(dir).spawn().map(drop)
    }

    /// An XDG base folder: its variable when that is set, else its default under `$HOME`.
    fn xdg_dir(variable: &str, default: &str) -> PathBuf {
        std::env::var_os(variable)
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
            .unwrap_or_else(|| PathBuf::from(std::env::var_os("HOME").unwrap_or_default()).join(default))
    }

    fn unit_path() -> PathBuf {
        xdg_dir("XDG_CONFIG_HOME", ".config").join("systemd/user/vrcxd-agent.service")
    }

    fn desktop_path() -> PathBuf {
        xdg_dir("XDG_DATA_HOME", ".local/share").join("applications").join(DESKTOP_FILE)
    }

    const DESKTOP_FILE: &str = "vrcxd-agent.desktop";

    /// The `.desktop` file that makes the agent open `vrcx://` links.
    pub fn desktop_entry(exe: &Path) -> String {
        let exe = exe.display().to_string().replace('\\', "\\\\").replace('"', "\\\"");
        format!(
            "[Desktop Entry]\nType=Application\nName=VRCXD agent\nComment=Opens vrcx:// links in the VRCXD web client\nExec=\"{exe}\" open-url %u\nMimeType=x-scheme-handler/vrcx;\nNoDisplay=true\nTerminal=false\n"
        )
    }

    /// A `systemd --user` unit started at login, and a `.desktop` handler for `vrcx://` links.
    /// `KillMode=process` leaves what the agent started running when the unit stops: a Steam that
    /// was closed until the agent launched VRChat is the agent's child, and would end with it.
    pub fn install() -> io::Result<Vec<String>> {
        let exe = current_exe()?;
        let unit = unit_path();
        std::fs::create_dir_all(unit.parent().unwrap())?;
        std::fs::write(
            &unit,
            format!(
                "[Unit]\nDescription=VRCXD agent: ships VRChat's logs to the VRCXD server\n\n[Service]\nExecStart=\"{}\" run\nRestart=on-failure\nRestartSec=10\nKillMode=process\n\n[Install]\nWantedBy=default.target\n",
                exe.display()
            ),
        )?;
        let status = Command::new("systemctl").args(["--user", "enable", "--now", "vrcxd-agent.service"]).status()?;
        if !status.success() {
            return Err(io::Error::other(format!("systemctl exited with {status}")));
        }
        let mut done = vec![format!("{}: enabled and started", unit.display())];

        let desktop = desktop_path();
        std::fs::create_dir_all(desktop.parent().unwrap())?;
        std::fs::write(&desktop, desktop_entry(&exe))?;
        // Neither tool is everywhere; the file alone is enough for desktops that read MimeType.
        let _ = Command::new("update-desktop-database").arg(desktop.parent().unwrap()).status();
        let linked = Command::new("xdg-mime")
            .args(["default", DESKTOP_FILE, "x-scheme-handler/vrcx"])
            .status()
            .is_ok_and(|s| s.success());
        done.push(format!(
            "{}: vrcx:// links open the web client's launch page{}",
            desktop.display(),
            if linked { "" } else { " (xdg-mime was not found; set it as the vrcx handler by hand)" }
        ));
        Ok(done)
    }

    pub fn uninstall() -> io::Result<Vec<String>> {
        let _ = Command::new("systemctl").args(["--user", "disable", "--now", "vrcxd-agent.service"]).status();
        let unit = unit_path();
        if unit.exists() {
            std::fs::remove_file(&unit)?;
        }
        let desktop = desktop_path();
        if desktop.exists() {
            std::fs::remove_file(&desktop)?;
            let _ = Command::new("update-desktop-database").arg(desktop.parent().unwrap()).status();
        }
        Ok(vec![format!("{}: disabled and removed", unit.display()), format!("{}: removed", desktop.display())])
    }

    pub fn installed() -> bool {
        unit_path().exists()
    }
}

#[cfg(test)]
pub(crate) mod tests {
    /// Runs the calling test again in a process of its own with these variables, since the
    /// environment is the whole process's and the other tests share it. True in that process.
    /// `test` is the test's `module_path!()` and name.
    pub(crate) fn in_child(test: &str, variables: &[(&str, &std::ffi::OsStr)]) -> bool {
        const CHILD: &str = "VRCXD_TEST_CHILD";
        if std::env::var_os(CHILD).is_some() {
            return true;
        }
        let name = test.split_once("::").unwrap().1;
        let out = std::process::Command::new(std::env::current_exe().unwrap())
            .args(["--exact", name, "--include-ignored", "--nocapture"])
            .env(CHILD, "1")
            .envs(variables.iter().copied())
            .output()
            .unwrap();
        let text = String::from_utf8_lossy(&out.stdout);
        let errors = String::from_utf8_lossy(&out.stderr);
        assert!(out.status.success() && text.contains("1 passed"), "{text}{errors}");
        false
    }

    /// A folder of stand-ins for the programs the agent runs, each writing what it was asked to
    /// `calls`, and the `PATH` that finds them first.
    #[cfg(target_os = "linux")]
    pub(crate) fn fake_programs(dir: &std::path::Path, names: &[&str]) -> std::ffi::OsString {
        use std::os::unix::fs::PermissionsExt;
        let bin = dir.join("bin");
        std::fs::create_dir_all(&bin).unwrap();
        for name in names {
            let script = bin.join(name);
            let calls = dir.join("calls");
            std::fs::write(&script, format!("#!/bin/sh\necho \"{name} $*\" >> '{}'\n", calls.display())).unwrap();
            std::fs::set_permissions(&script, std::fs::Permissions::from_mode(0o755)).unwrap();
        }
        let rest = std::env::var_os("PATH").unwrap_or_default();
        std::env::join_paths(std::iter::once(bin).chain(std::env::split_paths(&rest))).unwrap()
    }

    // Opening a folder on Linux ran GNOME's file manager by name, which other desktops do not have:
    // a web page opened instead. And "Open folder" on a picture opened the picture, not its folder.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_1246_1295_1288_folders_open_in_the_desktops_own_file_manager() {
        let dir = tempfile::tempdir().unwrap();
        let path = fake_programs(dir.path(), &["xdg-open", "nautilus"]);
        let test = concat!(module_path!(), "::upstream_1246_1295_1288_folders_open_in_the_desktops_own_file_manager");
        if !in_child(test, &[("PATH", &path), ("VRCXD_TEST_DIR", dir.path().as_os_str())]) {
            return;
        }
        let dir = std::path::PathBuf::from(std::env::var_os("VRCXD_TEST_DIR").unwrap());
        let photos = dir.join("photos");
        std::fs::create_dir_all(photos.join("2025-01")).unwrap();
        let shot = photos.join("2025-01/VRChat_a.png");
        std::fs::write(&shot, b"x").unwrap();
        let calls = || std::fs::read_to_string(dir.join("calls")).unwrap_or_default();
        let wait_for = |lines: usize| {
            for _ in 0..100 {
                if calls().lines().count() >= lines {
                    break;
                }
                std::thread::sleep(std::time::Duration::from_millis(50));
            }
        };

        super::open_folder(&photos, None).unwrap();
        wait_for(1);
        // A file is shown by opening the folder it is in.
        super::open_folder(&photos, Some(&shot)).unwrap();
        wait_for(2);

        assert_eq!(
            calls().lines().collect::<Vec<_>>(),
            [format!("xdg-open {}", photos.display()), format!("xdg-open {}", photos.join("2025-01").display())]
        );
    }

    // A PC that had no applications folder yet got no desktop entry, so links opened nothing.
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_1397_install_makes_the_applications_folder_it_needs() {
        let dir = tempfile::tempdir().unwrap();
        let path = fake_programs(dir.path(), &["systemctl", "update-desktop-database", "xdg-mime"]);
        let (config, data) = (dir.path().join("config"), dir.path().join("data"));
        let test = concat!(module_path!(), "::upstream_1397_install_makes_the_applications_folder_it_needs");
        let variables =
            [("PATH", path.as_os_str()), ("XDG_CONFIG_HOME", config.as_os_str()), ("XDG_DATA_HOME", data.as_os_str())];
        if !in_child(test, &variables) {
            return;
        }
        let data = std::path::PathBuf::from(std::env::var_os("XDG_DATA_HOME").unwrap());
        assert!(!data.exists());

        super::install().unwrap();

        let entry = std::fs::read_to_string(data.join("applications/vrcxd-agent.desktop")).unwrap();
        assert!(entry.contains("MimeType=x-scheme-handler/vrcx;\n"));
        // Stopping the agent leaves the Steam and the game it started running.
        let config = std::path::PathBuf::from(std::env::var_os("XDG_CONFIG_HOME").unwrap());
        let unit = std::fs::read_to_string(config.join("systemd/user/vrcxd-agent.service")).unwrap();
        assert!(unit.contains("\nKillMode=process\n"), "{unit}");
    }

    // On Linux the running game was not seen, so nothing that follows it happened: Proton's process
    // is named VRChat.exe, and it was looked for without the ".exe".
    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_1474_1444_702_protons_vrchat_process_is_seen_as_the_game() {
        use std::os::unix::process::CommandExt;
        let dir = tempfile::tempdir().unwrap();
        // A link, so the process is named as Proton's is without copying a program.
        let game = dir.path().join("VRChat.exe");
        std::os::unix::fs::symlink("/bin/sleep", &game).unwrap();
        let mut child = std::process::Command::new(&game).arg0("sleep").arg("30").spawn().unwrap();

        let found = super::processes_named(crate::game::GAME_PROCESS);
        let count = crate::game::running_game_processes();
        let _ = child.kill();
        let _ = child.wait();

        assert!(found.contains(&child.id()), "{found:?}");
        assert!(count >= 1);
    }

    // The running game was not noticed on Linux, so auto-accept and desktop notifications stopped: the
    // process was looked for under another spelling of its name. No case of it may matter.
    #[test]
    fn upstream_1454_a_process_is_found_whatever_the_case_of_its_name() {
        let me = std::process::id();
        // This test's own process stands in for the game, so nothing is started.
        #[cfg(windows)]
        let name = super::processes().into_iter().find(|p| p.pid == me).expect("listed").name;
        #[cfg(not(windows))]
        let name = std::fs::read_to_string("/proc/self/comm").unwrap().trim().to_owned();

        for spelled in [name.to_ascii_lowercase(), name.to_ascii_uppercase()] {
            assert!(super::processes_named(&spelled).contains(&me), "{spelled}");
        }
    }

    #[test]
    fn this_process_is_in_the_process_list() {
        let me = std::process::id();
        #[cfg(windows)]
        {
            let row = super::processes().into_iter().find(|p| p.pid == me).expect("listed");
            assert!(row.parent != 0 && row.name.ends_with(".exe"));
            assert!(super::processes_named(&row.name).contains(&me));
        }
        #[cfg(not(windows))]
        assert!(super::process_ids().contains(&me));
    }

    /// The strings Windows takes and gives: NUL-terminated UTF-16 out (`wide`), and back
    /// (`from_wide`) for a process's arguments and the Pictures folder.
    #[cfg(windows)]
    #[test]
    fn windows_strings_go_out_and_come_back_as_utf16() {
        assert_eq!(super::wide("ab"), vec![u16::from(b'a'), u16::from(b'b'), 0]);
        assert_eq!(
            super::wide(std::path::Path::new("Grüße")),
            "Grüße".encode_utf16().chain(Some(0)).collect::<Vec<u16>>()
        );

        let args = super::process_arguments(std::process::id()).expect("this process's arguments");
        let exe = std::env::current_exe().unwrap();
        let first = std::path::Path::new(&args[0]).file_name().unwrap().to_owned();
        assert_eq!(first, exe.file_name().unwrap());

        let pictures = super::pictures_dir().expect("a Pictures folder");
        assert!(pictures.is_absolute());
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn upstream_1989_a_log_is_open_while_a_process_holds_it() {
        let dir = tempfile::tempdir().unwrap();
        let (path, other) = (dir.path().join("log"), dir.path().join("other"));
        std::fs::write(&other, "").unwrap();
        let file = std::fs::File::create(&path).unwrap();
        let me = std::process::id();
        assert_eq!(super::has_open(me, &path), Some(true));
        assert_eq!(super::has_open(me, &other), Some(false));
        drop(file);
        assert_eq!(super::has_open(me, &path), Some(false));
        assert_eq!(super::has_open(u32::MAX, &path), None);
    }

    // Clicking a link on Linux started another copy of the app instead of handing it over.
    #[cfg(not(windows))]
    #[test]
    fn upstream_1214_1352_the_desktop_entry_hands_links_to_open_url() {
        let entry = super::desktop_entry(std::path::Path::new("/opt/my agent/vrcxd-agent"));
        assert!(entry.contains("Exec=\"/opt/my agent/vrcxd-agent\" open-url %u\n"));
        assert!(entry.contains("MimeType=x-scheme-handler/vrcx;\n"));
    }
}
