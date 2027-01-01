//! The agent's icon in the Windows notification area, so a user can see that it runs, open the web
//! client and stop it without Task Manager. It follows the original's `TrayIcon` and `TrayMenu`
//! (`Dotnet/Cef/MainForm.Designer.cs`): a click opens the app, the menu has Open and Quit. The
//! original's DevTools and Force Crash belong to its window, which the agent does not have; the
//! state line and the logs folder stand in for the window the agent lacks.
//!
//! The original has no voice control. Its microphone switch, push to talk and feedback are here
//! because the agent has no window, and are shown only once voice is configured.
//!
//! On Linux, export the same menu over StatusNotifierItem when a session bus is available.

use std::sync::LazyLock;
use tokio::sync::watch;

use crate::voice;

#[cfg(any(windows, test))]
pub(crate) mod hotkey;

static VOICE: LazyLock<watch::Sender<()>> = LazyLock::new(|| watch::channel(()).0);

/// Shows the voice control's status again and takes up a changed push-to-talk key. Call it from
/// any thread when the voice settings or the status change; it only wakes the tray.
pub fn refresh_voice() {
    VOICE.send_replace(());
}

/// What the tray shows of the voice control.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Voice {
    enabled: bool,
    status: String,
    /// The line about the push-to-talk key, when one is set.
    hotkey: Option<String>,
}

impl Voice {
    /// None while voice is not configured.
    fn read(hotkey: Option<String>) -> Option<Self> {
        voice::configured().then(|| Self { enabled: voice::enabled(), status: voice::status(), hotkey })
    }

    /// The status on one line, short enough for a menu: it may quote what was heard or a long error.
    fn line(&self) -> String {
        const MAX: usize = 100;
        let mut text = self.status.split_whitespace().collect::<Vec<_>>().join(" ");
        if text.is_empty() {
            text = if self.enabled { "ready" } else { "microphone off" }.to_owned();
        }
        if let Some((end, _)) = text.char_indices().nth(MAX) {
            text.truncate(end);
            text.push('…');
        }
        format!("Voice: {text}")
    }
}

/// Carries out a voice command of the menu.
fn run_voice(command: Command) {
    match command {
        Command::EnableMicrophone => voice::set_enabled(true),
        Command::DisableMicrophone => voice::set_enabled(false),
        Command::PushToTalk => push_to_talk(),
        Command::CancelVoice => voice::cancel(),
        _ => return,
    }
    refresh_voice();
}

/// The microphone may have been turned off since the menu was drawn or the key was registered.
fn push_to_talk() {
    if voice::configured() && voice::enabled() {
        voice::push();
    }
}

static DOT: LazyLock<watch::Sender<bool>> = LazyLock::new(|| watch::channel(false).0);

pub fn set_dot(dot: bool) {
    DOT.send_if_modified(|old| {
        let changed = *old != dot;
        *old = dot;
        changed
    });
}

fn icon_pixels(dot: bool) -> Vec<u8> {
    let png = include_bytes!("../assets/vrcx-icon.png");
    let mut reader = png::Decoder::new(std::io::Cursor::new(png)).read_info().expect("bundled icon");
    let mut pixels = vec![0; 64 * 64 * 4];
    reader.next_frame(&mut pixels).expect("64px RGBA icon");
    if dot {
        for (i, pixel) in pixels.as_chunks_mut::<4>().0.iter_mut().enumerate() {
            let x = i as i32 % 64 - 50;
            let y = i as i32 / 64 - 14;
            if x * x + y * y <= 13 * 13 {
                pixel.copy_from_slice(&[239, 68, 68, 255]);
            }
        }
    }
    pixels
}

#[cfg(target_os = "linux")]
pub use linux::serve_linux;

#[cfg(target_os = "linux")]
mod linux {
    use super::*;
    use crate::{config::Config, platform, status::Status};
    use ksni::TrayMethods;
    struct Icon {
        dot: bool,
        quit: Option<tokio::sync::oneshot::Sender<()>>,
    }
    impl Icon {
        fn run(&mut self, command: Command) {
            let path = match command {
                Command::OpenWeb => Config::load().web_base().to_string(),
                Command::VoiceSettings => return voice::settings::open(),
                Command::OpenLogs => platform::data_dir().join("logs").to_string_lossy().into_owned(),
                Command::StopAlarm => {
                    crate::actions::notify::stop_alarm();
                    return;
                }
                Command::EnableMicrophone | Command::DisableMicrophone | Command::PushToTalk | Command::CancelVoice => {
                    run_voice(command);
                    return;
                }
                Command::Quit => {
                    if let Some(tx) = self.quit.take() {
                        let _ = tx.send(());
                    }
                    return;
                }
            };
            if !path.is_empty()
                && let Err(err) = platform::open_url(&path)
            {
                tracing::warn!("could not open tray item: {err}");
            }
        }
    }
    impl ksni::Tray for Icon {
        fn id(&self) -> String {
            "vrcxd-agent".into()
        }
        fn title(&self) -> String {
            "VRCXD".into()
        }
        fn activate(&mut self, _: i32, _: i32, _: Option<String>) {
            self.run(Command::OpenWeb);
        }
        fn icon_pixmap(&self) -> Vec<ksni::Icon> {
            let mut data = icon_pixels(self.dot);
            for pixel in data.as_chunks_mut::<4>().0 {
                pixel.rotate_right(1);
            }
            vec![ksni::Icon { width: 64, height: 64, data }]
        }
        fn menu(&self) -> Vec<ksni::MenuItem<Self>> {
            use ksni::menu::StandardItem;
            // Linux has no shortcut that works on every desktop without a library of its own.
            let hotkey = voice::hotkey()
                .filter(|key| !key.trim().is_empty())
                .map(|_| "Push-to-talk key: works on Windows only".to_owned());
            let voice = Voice::read(hotkey);
            menu(Status::read().map(|s| s.state).as_deref(), &Config::load().web_base(), voice.as_ref())
                .into_iter()
                .map(|entry| match entry {
                    Entry::Separator => ksni::MenuItem::Separator,
                    // A single underscore marks the next letter as the item's access key.
                    Entry::Note(label) => {
                        StandardItem { label: label.replace('_', "__"), enabled: false, ..Default::default() }.into()
                    }
                    Entry::Item { command, label, enabled } => StandardItem {
                        label: label.into(),
                        enabled,
                        activate: Box::new(move |tray: &mut Self, _| tray.run(command)),
                        ..Default::default()
                    }
                    .into(),
                })
                .collect()
        }
    }
    pub async fn serve_linux(quit: tokio::sync::oneshot::Sender<()>) {
        let mut dots = DOT.subscribe();
        let mut voice = VOICE.subscribe();
        let icon = Icon { dot: *dots.borrow_and_update(), quit: Some(quit) };
        let Ok(handle) = icon.spawn().await else {
            tracing::info!("no desktop tray available");
            return;
        };
        loop {
            // An update draws the menu again, which is all a change of the voice status needs.
            tokio::select! {
                Ok(()) = dots.changed() => {}
                Ok(()) = voice.changed() => {}
                else => return,
            }
            let dot = *dots.borrow_and_update();
            handle.update(move |tray| tray.dot = dot).await;
        }
    }

    #[cfg(test)]
    mod tests {
        use super::*;
        use ksni::Tray;

        #[test]
        fn quit_works_with_or_without_a_desktop_activation_token() {
            for token in [None, Some("test-token".to_owned())] {
                let (send, mut receive) = tokio::sync::oneshot::channel();
                let mut icon = Icon { dot: false, quit: Some(send) };
                let quit = icon
                    .menu()
                    .into_iter()
                    .find_map(|entry| match entry {
                        ksni::MenuItem::Standard(item) if item.label == "Quit" => Some(item),
                        _ => None,
                    })
                    .unwrap();
                (quit.activate)(&mut icon, token);
                assert_eq!(receive.try_recv(), Ok(()));
            }
        }
    }
}

/// One line of the icon's menu.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Entry {
    /// Greyed text: what the agent is doing.
    Note(String),
    Item {
        command: Command,
        label: &'static str,
        enabled: bool,
    },
    Separator,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Command {
    OpenWeb = 1,
    OpenLogs = 2,
    Quit = 3,
    StopAlarm = 4,
    EnableMicrophone = 5,
    DisableMicrophone = 6,
    PushToTalk = 7,
    CancelVoice = 8,
    VoiceSettings = 9,
}

#[cfg(any(windows, test))]
impl Command {
    fn from_id(id: usize) -> Option<Self> {
        [
            Self::OpenWeb,
            Self::OpenLogs,
            Self::Quit,
            Self::StopAlarm,
            Self::EnableMicrophone,
            Self::DisableMicrophone,
            Self::PushToTalk,
            Self::CancelVoice,
            Self::VoiceSettings,
        ]
        .into_iter()
        .find(|c| *c as usize == id)
    }
}

/// The menu for the agent's state (`status.json`'s, when there is one), its web client address
/// and the voice control, when it is configured.
pub fn menu(state: Option<&str>, web_base: &str, voice: Option<&Voice>) -> Vec<Entry> {
    let mut entries = vec![
        Entry::Note(state_line(state)),
        Entry::Separator,
        Entry::Item { command: Command::OpenWeb, label: "Open VRCXD", enabled: !web_base.is_empty() },
        Entry::Item { command: Command::StopAlarm, label: "Stop alarm", enabled: true },
        Entry::Item { command: Command::VoiceSettings, label: "Voice settings…", enabled: true },
        Entry::Item { command: Command::OpenLogs, label: "Open logs folder", enabled: true },
        Entry::Separator,
    ];
    if let Some(voice) = voice {
        // Enable and disable are two commands rather than one toggle, so a menu left open while
        // the switch changes elsewhere still does what it says.
        let (switch, label) = if voice.enabled {
            (Command::DisableMicrophone, "Disable microphone")
        } else {
            (Command::EnableMicrophone, "Enable microphone")
        };
        entries.push(Entry::Note(voice.line()));
        entries.extend(voice.hotkey.clone().map(Entry::Note));
        entries.extend([
            Entry::Item { command: switch, label, enabled: true },
            Entry::Item { command: Command::PushToTalk, label: "Push to talk", enabled: voice.enabled },
            Entry::Item { command: Command::CancelVoice, label: "Cancel voice command", enabled: voice.enabled },
            Entry::Separator,
        ]);
    }
    entries.push(Entry::Item { command: Command::Quit, label: "Quit", enabled: true });
    entries
}

fn state_line(state: Option<&str>) -> String {
    match state.map(str::trim).filter(|s| !s.is_empty()) {
        Some(state) => {
            let mut chars = state.chars();
            chars.next().map(|c| c.to_uppercase().chain(chars).collect()).unwrap_or_default()
        }
        None => "Starting".to_owned(),
    }
}

/// The text shown on hover. The shell holds at most 127 UTF-16 units of it, so a long state (a
/// connection error) is cut short with an ellipsis rather than mid-character by the shell.
#[cfg(any(windows, test))]
pub fn tooltip(state: Option<&str>, voice: Option<&Voice>) -> Vec<u16> {
    const MAX: usize = 127;
    let mut text = format!("VRCXD agent: {}", state_line(state));
    if let Some(voice) = voice {
        text = format!("{text}\n{}", voice.line());
    }
    let wide: Vec<u16> = text.encode_utf16().collect();
    if wide.len() <= MAX {
        return wide;
    }
    let mut cut = String::new();
    for c in text.chars() {
        if cut.encode_utf16().count() + c.len_utf16() > MAX - 1 {
            break;
        }
        cut.push(c);
    }
    cut.push('…');
    cut.encode_utf16().collect()
}

#[cfg(windows)]
pub use imp::{Tray, show_settings};

#[cfg(windows)]
mod imp {
    use std::cell::RefCell;
    use std::time::{Duration, Instant};

    use tokio::sync::oneshot;
    use tracing::{info, warn};
    use windows_sys::Win32::Foundation::{HWND, LPARAM, LRESULT, POINT, WPARAM};
    use windows_sys::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows_sys::Win32::UI::Shell::{
        NIF_ICON, NIF_MESSAGE, NIF_SHOWTIP, NIF_TIP, NIM_ADD, NIM_DELETE, NIM_MODIFY, NIM_SETVERSION, NIN_SELECT,
        NINF_KEY, NOTIFYICON_VERSION_4, NOTIFYICONDATAW, Shell_NotifyIconW,
    };
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        AppendMenuW, CreateIconFromResourceEx, CreatePopupMenu, CreateWindowExW, DefWindowProcW, DestroyIcon,
        DestroyMenu, DestroyWindow, DispatchMessageW, GetCursorPos, GetMessageW, GetSystemMetrics, HICON,
        IDI_APPLICATION, LR_DEFAULTCOLOR, LoadIconW, MF_GRAYED, MF_SEPARATOR, MF_STRING, MSG, PostMessageW,
        PostQuitMessage, RegisterClassW, RegisterWindowMessageW, SM_CXSMICON, SM_CYSMICON, SetForegroundWindow,
        TPM_NONOTIFY, TPM_RETURNCMD, TPM_RIGHTBUTTON, TrackPopupMenu, TranslateMessage, WM_APP, WM_CLOSE,
        WM_CONTEXTMENU, WM_DESTROY, WM_HOTKEY, WM_MOUSEMOVE, WM_NULL, WNDCLASSW,
    };

    use super::hotkey::{self, Binding};
    use super::{Command, Entry, Voice, menu, tooltip, voice};
    use crate::config::Config;
    use crate::platform::{self, wide};
    use crate::status::Status;

    const CALLBACK: u32 = WM_APP + 1;
    /// Enter or Space on the focused icon; shellapi.h defines it, windows-sys does not.
    const NIN_KEYSELECT: u32 = NIN_SELECT | NINF_KEY;
    const UPDATE_DOT: u32 = WM_APP + 2;
    const UPDATE_VOICE: u32 = WM_APP + 3;
    const OPEN_SETTINGS: u32 = WM_APP + 4;

    pub fn show_settings() -> bool {
        let class = wide("VRCXDAgentTray");
        // SAFETY: Only a fixed menu command crosses processes, never a pointer or user input.
        unsafe {
            let window = windows_sys::Win32::UI::WindowsAndMessaging::FindWindowW(class.as_ptr(), class.as_ptr());
            !window.is_null() && PostMessageW(window, OPEN_SETTINGS, 0, 0) != 0
        }
    }

    struct State {
        quit: Option<oneshot::Sender<()>>,
        icon: HICON,
        taskbar_created: u32,
        tip_read: Option<Instant>,
        hotkey: Binding,
    }

    thread_local! {
        static STATE: RefCell<Option<State>> = const { RefCell::new(None) };
    }

    /// The icon, on a thread of its own: a notification icon needs a window and a message loop,
    /// which the agent's one tokio thread cannot run. The thread sleeps in `GetMessageW` until the
    /// user touches the icon. Dropping this removes the icon.
    pub struct Tray {
        window: usize,
        thread: Option<std::thread::JoinHandle<()>>,
        updates: tokio::task::JoinHandle<()>,
    }

    impl Tray {
        /// Shows the icon; `quit` is sent when the user picks Quit. None when there is no shell to
        /// show it in, which the agent runs on without.
        pub fn spawn(quit: oneshot::Sender<()>) -> Option<Self> {
            let (ready_tx, ready_rx) = std::sync::mpsc::channel();
            let thread = std::thread::Builder::new()
                .name("tray".into())
                .spawn(move || {
                    let window = create(quit);
                    let ok = !window.is_null();
                    let _ = ready_tx.send(window as usize);
                    if ok {
                        message_loop();
                    }
                })
                .ok()?;
            let window = ready_rx.recv().ok().filter(|w| *w != 0);
            if window.is_none() {
                warn!("could not add the notification area icon");
                let _ = thread.join();
                return None;
            }
            let window = window?;
            let mut dots = super::DOT.subscribe();
            let mut voice = super::VOICE.subscribe();
            // What voice announced before the subscription above would otherwise be missed.
            voice.mark_changed();
            let updates = tokio::spawn(async move {
                loop {
                    let message = tokio::select! {
                        Ok(()) = dots.changed() => UPDATE_DOT,
                        Ok(()) = voice.changed() => UPDATE_VOICE,
                        else => return,
                    };
                    // SAFETY: no pointers cross threads. The tray thread owns its icons.
                    unsafe { PostMessageW(window as HWND, message, 0, 0) };
                }
            });
            Some(Self { window, thread: Some(thread), updates })
        }
    }

    impl Drop for Tray {
        fn drop(&mut self) {
            self.updates.abort();
            // SAFETY: posting to a window that is gone fails and does nothing.
            unsafe { PostMessageW(self.window as HWND, WM_CLOSE, 0, 0) };
            if let Some(thread) = self.thread.take() {
                let _ = thread.join();
            }
        }
    }

    fn create(quit: oneshot::Sender<()>) -> HWND {
        let class = wide("VRCXDAgentTray");
        // SAFETY: the class and window names outlive the calls; the window belongs to this
        // thread, which runs its message loop.
        unsafe {
            let instance = GetModuleHandleW(std::ptr::null());
            let wc = WNDCLASSW {
                lpfnWndProc: Some(window_proc),
                hInstance: instance,
                lpszClassName: class.as_ptr(),
                ..std::mem::zeroed()
            };
            RegisterClassW(&wc);
            STATE.with(|s| {
                *s.borrow_mut() = Some(State {
                    quit: Some(quit),
                    icon: load_icon(),
                    // Explorer sends this to every top-level window when it restarts; the icon is
                    // gone then and is added again. A message-only window would not hear it.
                    taskbar_created: RegisterWindowMessageW(wide("TaskbarCreated").as_ptr()),
                    tip_read: None,
                    hotkey: Binding::default(),
                })
            });
            let window = CreateWindowExW(
                0,
                class.as_ptr(),
                class.as_ptr(),
                0,
                0,
                0,
                0,
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                instance,
                std::ptr::null(),
            );
            if window.is_null() || !add_icon(window) {
                if !window.is_null() {
                    DestroyWindow(window);
                }
                return std::ptr::null_mut();
            }
            window
        }
    }

    fn message_loop() {
        // SAFETY: msg is written by GetMessageW before it is read.
        unsafe {
            let mut msg: MSG = std::mem::zeroed();
            while GetMessageW(&mut msg, std::ptr::null_mut(), 0, 0) > 0 {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }
    }

    /// The VRCX icon the notifications use, at the small icon size. Windows decodes the PNG
    /// itself; the stock application icon stands in should it not.
    fn load_icon() -> HICON {
        let mut bytes = Vec::new();
        let mut encoder = png::Encoder::new(&mut bytes, 64, 64);
        encoder.set_color(png::ColorType::Rgba);
        encoder
            .write_header()
            .expect("icon header")
            .write_image_data(&super::icon_pixels(*super::DOT.borrow()))
            .expect("icon pixels");
        // SAFETY: bytes is a whole PNG, which CreateIconFromResourceEx takes as icon bits.
        unsafe {
            let icon = CreateIconFromResourceEx(
                bytes.as_ptr(),
                bytes.len() as u32,
                1,
                0x0003_0000,
                GetSystemMetrics(SM_CXSMICON),
                GetSystemMetrics(SM_CYSMICON),
                LR_DEFAULTCOLOR,
            );
            if icon.is_null() { LoadIconW(std::ptr::null_mut(), IDI_APPLICATION) } else { icon }
        }
    }

    fn icon_data(window: HWND) -> NOTIFYICONDATAW {
        // SAFETY: NOTIFYICONDATAW is plain data; zero is its empty value.
        let mut data: NOTIFYICONDATAW = unsafe { std::mem::zeroed() };
        data.cbSize = size_of::<NOTIFYICONDATAW>() as u32;
        data.hWnd = window;
        data.uID = 1;
        data
    }

    fn set_tip(data: &mut NOTIFYICONDATAW) {
        let tip = tooltip(Status::read().map(|s| s.state).as_deref(), Voice::read(None).as_ref());
        data.szTip[..tip.len()].copy_from_slice(&tip);
    }

    fn add_icon(window: HWND) -> bool {
        let mut data = icon_data(window);
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        data.uCallbackMessage = CALLBACK;
        data.hIcon = STATE.with(|s| s.borrow().as_ref().map_or(std::ptr::null_mut(), |s| s.icon));
        set_tip(&mut data);
        data.Anonymous.uVersion = NOTIFYICON_VERSION_4;
        // SAFETY: data is filled in as the API asks.
        unsafe { Shell_NotifyIconW(NIM_ADD, &data) != 0 && Shell_NotifyIconW(NIM_SETVERSION, &data) != 0 }
    }

    fn remove_icon(window: HWND) {
        let data = icon_data(window);
        // SAFETY: as in add_icon.
        unsafe { Shell_NotifyIconW(NIM_DELETE, &data) };
    }

    /// Reads the state again for the tooltip when the pointer comes to the icon, at most once a
    /// second, so the tooltip is current without the tray reading the status file on a timer.
    fn refresh_tip(window: HWND) {
        let due = STATE.with(|s| {
            let mut s = s.borrow_mut();
            let Some(s) = s.as_mut() else { return false };
            if s.tip_read.is_some_and(|t| t.elapsed() < Duration::from_secs(1)) {
                return false;
            }
            s.tip_read = Some(Instant::now());
            true
        });
        if due {
            show_tip(window);
        }
    }

    fn show_tip(window: HWND) {
        let mut data = icon_data(window);
        data.uFlags = NIF_TIP | NIF_SHOWTIP;
        set_tip(&mut data);
        // SAFETY: as in add_icon.
        unsafe { Shell_NotifyIconW(NIM_MODIFY, &data) };
    }

    /// Holds the push-to-talk key while the microphone is on, and leaves it to other programs while
    /// it is off. Returns the menu's line about the key.
    fn sync_hotkey(window: HWND) -> Option<String> {
        let wanted = if voice::configured() && voice::enabled() { voice::hotkey() } else { None };
        STATE.with(|s| {
            let mut s = s.borrow_mut();
            let binding = &mut s.as_mut()?.hotkey;
            binding.update(wanted, |key| hotkey::register(window, key), || hotkey::unregister(window));
            binding.note.clone()
        })
    }

    fn show_menu(window: HWND) {
        let config = Config::load();
        let voice = Voice::read(sync_hotkey(window));
        let entries = menu(Status::read().map(|s| s.state).as_deref(), &config.web_base(), voice.as_ref());
        // SAFETY: the menu is destroyed below; the labels outlive AppendMenuW, which copies them.
        // SetForegroundWindow and the WM_NULL after are what make the menu close when the user
        // clicks elsewhere (the shell's documented quirk for notification icon menus).
        let picked = unsafe {
            let popup = CreatePopupMenu();
            if popup.is_null() {
                return;
            }
            for entry in &entries {
                match entry {
                    // A single & marks the next letter as the item's access key.
                    Entry::Note(text) => {
                        AppendMenuW(popup, MF_STRING | MF_GRAYED, 0, wide(text.replace('&', "&&")).as_ptr())
                    }
                    Entry::Item { command, label, enabled } => AppendMenuW(
                        popup,
                        if *enabled { MF_STRING } else { MF_STRING | MF_GRAYED },
                        *command as usize,
                        wide(label).as_ptr(),
                    ),
                    Entry::Separator => AppendMenuW(popup, MF_SEPARATOR, 0, std::ptr::null()),
                };
            }
            let mut at = POINT { x: 0, y: 0 };
            GetCursorPos(&mut at);
            SetForegroundWindow(window);
            let picked = TrackPopupMenu(
                popup,
                TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY,
                at.x,
                at.y,
                0,
                window,
                std::ptr::null(),
            );
            PostMessageW(window, WM_NULL, 0, 0);
            DestroyMenu(popup);
            picked
        };
        if let Some(command) = Command::from_id(picked as usize) {
            run(window, command, &config);
        }
    }

    fn run(window: HWND, command: Command, config: &Config) {
        match command {
            Command::OpenWeb => {
                let _ = platform::open_url(&config.web_base()).inspect_err(|e| warn!("{e}"));
            }
            Command::VoiceSettings => voice::settings::open(),
            Command::StopAlarm => crate::actions::notify::stop_alarm(),
            Command::EnableMicrophone | Command::DisableMicrophone | Command::PushToTalk | Command::CancelVoice => {
                super::run_voice(command)
            }
            Command::OpenLogs => {
                let logs = platform::data_dir().join("logs");
                let _ = platform::open_url(&logs.to_string_lossy()).inspect_err(|e| warn!("{e}"));
            }
            Command::Quit => {
                info!("quit from the notification area icon");
                remove_icon(window);
                if let Some(quit) = STATE.with(|s| s.borrow_mut().as_mut().and_then(|s| s.quit.take())) {
                    let _ = quit.send(());
                }
            }
        }
    }

    /// A panic must not unwind into Windows, which would abort the whole agent without a word: it
    /// is caught here, logged by the panic hook, and the message counts as handled.
    unsafe extern "system" fn window_proc(window: HWND, message: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
        std::panic::catch_unwind(|| handle(window, message, wparam, lparam)).unwrap_or(0)
    }

    fn handle(window: HWND, message: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
        let taskbar_created = STATE.with(|s| s.borrow().as_ref().map_or(0, |s| s.taskbar_created));
        match message {
            UPDATE_DOT => {
                STATE.with(|slot| {
                    if let Some(state) = slot.borrow_mut().as_mut() {
                        let mut data = icon_data(window);
                        data.uFlags = NIF_ICON;
                        data.hIcon = load_icon();
                        let old = std::mem::replace(&mut state.icon, data.hIcon);
                        // SAFETY: both handles were created on this thread by load_icon.
                        unsafe {
                            Shell_NotifyIconW(NIM_MODIFY, &data);
                            DestroyIcon(old);
                        }
                    }
                });
                0
            }
            OPEN_SETTINGS => {
                voice::settings::open();
                0
            }
            UPDATE_VOICE => {
                sync_hotkey(window);
                show_tip(window);
                0
            }
            WM_HOTKEY => {
                super::run_voice(Command::PushToTalk);
                0
            }
            CALLBACK => {
                // NOTIFYICON_VERSION_4: the event is the low word of lparam.
                match (lparam & 0xffff) as u32 {
                    NIN_SELECT | NIN_KEYSELECT => {
                        let config = Config::load();
                        if !config.web_base().is_empty() {
                            run(window, Command::OpenWeb, &config);
                        } else {
                            show_menu(window);
                        }
                    }
                    WM_CONTEXTMENU => show_menu(window),
                    WM_MOUSEMOVE => refresh_tip(window),
                    _ => {}
                }
                0
            }
            WM_CLOSE => {
                remove_icon(window);
                // SAFETY: the window is this thread's own.
                unsafe { DestroyWindow(window) };
                0
            }
            WM_DESTROY => {
                hotkey::unregister(window);
                if let Some(state) = STATE.with(|s| s.borrow_mut().take()) {
                    // SAFETY: the icon was made by load_icon; a stock icon ignores this.
                    unsafe { DestroyIcon(state.icon) };
                }
                // SAFETY: ends this thread's message loop.
                unsafe { PostQuitMessage(0) };
                0
            }
            m if m != 0 && m == taskbar_created => {
                add_icon(window);
                0
            }
            // SAFETY: the default handling of a message this window does not handle itself.
            _ => unsafe { DefWindowProcW(window, message, wparam, lparam) },
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tray_dot_changes_only_the_badge_area() {
        let plain = icon_pixels(false);
        let lit = icon_pixels(true);
        assert_ne!(lit, plain);
        assert_eq!(&plain[64 * 32 * 4..], &lit[64 * 32 * 4..]);
        let center = (64 * 14 + 50) * 4;
        assert_eq!(&lit[center..center + 4], &[239, 68, 68, 255]);
    }

    #[test]
    fn the_menu_shows_the_state_and_offers_the_web_client_when_there_is_one() {
        let entries = menu(Some("connected"), "http://server:5280", None);
        assert_eq!(entries[0], Entry::Note("Connected".into()));
        assert_eq!(entries[2], Entry::Item { command: Command::OpenWeb, label: "Open VRCXD", enabled: true });
        assert!(entries.contains(&Entry::Item { command: Command::StopAlarm, label: "Stop alarm", enabled: true }));
        assert!(entries.contains(&Entry::Item {
            command: Command::VoiceSettings,
            label: "Voice settings…",
            enabled: true
        }));
        assert_eq!(entries.last(), Some(&Entry::Item { command: Command::Quit, label: "Quit", enabled: true }));
    }

    #[test]
    fn without_an_address_the_web_client_is_greyed_out() {
        let entries = menu(None, "", None);
        assert_eq!(entries[0], Entry::Note("Starting".into()));
        assert_eq!(entries[2], Entry::Item { command: Command::OpenWeb, label: "Open VRCXD", enabled: false });
    }

    #[test]
    fn each_command_comes_back_from_its_menu_id() {
        for command in [
            Command::OpenWeb,
            Command::OpenLogs,
            Command::VoiceSettings,
            Command::StopAlarm,
            Command::Quit,
            Command::EnableMicrophone,
            Command::DisableMicrophone,
            Command::PushToTalk,
            Command::CancelVoice,
        ] {
            assert_eq!(Command::from_id(command as usize), Some(command));
        }
        assert_eq!(Command::from_id(0), None);
    }

    #[test]
    fn the_tooltip_fits_the_shell_and_cuts_a_long_state_whole() {
        assert_eq!(String::from_utf16(&tooltip(Some("connected"), None)).unwrap(), "VRCXD agent: Connected");
        let long = format!("could not connect: {}", "é".repeat(200));
        let tip = tooltip(Some(&long), None);
        assert!(tip.len() <= 127);
        let text = String::from_utf16(&tip).unwrap();
        assert!(text.starts_with("VRCXD agent: Could not connect: é"));
        assert!(text.ends_with('…'));
    }

    fn voice(enabled: bool, status: &str) -> Voice {
        Voice { enabled, status: status.into(), hotkey: None }
    }

    fn item(entries: &[Entry], wanted: Command) -> Option<(&'static str, bool)> {
        entries.iter().find_map(|entry| match entry {
            Entry::Item { command, label, enabled } if *command == wanted => Some((*label, *enabled)),
            _ => None,
        })
    }

    #[test]
    fn the_microphone_switch_offers_the_other_state_and_push_to_talk_needs_it_on() {
        let on = menu(None, "", Some(&voice(true, "listening")));
        assert!(on.contains(&Entry::Note("Voice: listening".into())));
        assert_eq!(item(&on, Command::DisableMicrophone), Some(("Disable microphone", true)));
        assert_eq!(item(&on, Command::EnableMicrophone), None);
        assert_eq!(item(&on, Command::PushToTalk), Some(("Push to talk", true)));
        assert_eq!(item(&on, Command::CancelVoice), Some(("Cancel voice command", true)));

        let off = menu(None, "", Some(&voice(false, "")));
        assert!(off.contains(&Entry::Note("Voice: microphone off".into())));
        assert_eq!(item(&off, Command::EnableMicrophone), Some(("Enable microphone", true)));
        assert_eq!(item(&off, Command::DisableMicrophone), None);
        assert_eq!(item(&off, Command::PushToTalk), Some(("Push to talk", false)));
        assert_eq!(item(&off, Command::CancelVoice), Some(("Cancel voice command", false)));
    }

    #[test]
    fn voice_is_absent_until_it_is_configured() {
        let entries = menu(None, "", None);
        for command in
            [Command::EnableMicrophone, Command::DisableMicrophone, Command::PushToTalk, Command::CancelVoice]
        {
            assert_eq!(item(&entries, command), None);
        }
        assert_eq!(entries.iter().filter(|e| matches!(e, Entry::Note(_))).count(), 1);
    }

    #[test]
    fn the_menu_says_which_push_to_talk_key_is_set_or_why_none_is() {
        let note = "Push-to-talk key F9 not set: already registered";
        let entries = menu(None, "", Some(&Voice { hotkey: Some(note.into()), ..voice(true, "") }));
        assert!(entries.contains(&Entry::Note("Voice: ready".into())));
        assert!(entries.contains(&Entry::Note(note.into())));
    }

    #[test]
    fn a_long_voice_status_is_cut_to_one_short_line() {
        assert_eq!(voice(true, "microphone failed:\n  no\tdevice ").line(), "Voice: microphone failed: no device");
        let line = voice(true, &"é".repeat(200)).line();
        assert_eq!(line, format!("Voice: {}…", "é".repeat(100)));
    }

    #[test]
    fn the_tooltip_carries_the_voice_status_within_the_shells_limit() {
        let tip = tooltip(Some("connected"), Some(&voice(true, "sent: invite")));
        assert_eq!(String::from_utf16(&tip).unwrap(), "VRCXD agent: Connected\nVoice: sent: invite");
        assert!(tooltip(Some("connected"), Some(&voice(true, &"𝄞".repeat(200)))).len() <= 127);
    }

    #[test]
    fn a_voice_refresh_wakes_the_tray() {
        let mut updates = VOICE.subscribe();
        updates.borrow_and_update();
        refresh_voice();
        assert!(updates.has_changed().unwrap());
    }
}
