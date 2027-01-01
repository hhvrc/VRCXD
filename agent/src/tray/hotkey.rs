//! The keyboard shortcut that starts push to talk while another window (VRChat) has the focus. It
//! is Windows' `RegisterHotKey`: Windows posts the tray's window a message when the keys are
//! pressed, so nothing polls or hooks the keyboard. The original has no such shortcut.
//!
//! Controllers are not offered: XInput has no event for a button and would have to be polled.

const MOD_ALT: u32 = 0x1;
const MOD_CONTROL: u32 = 0x2;
const MOD_SHIFT: u32 = 0x4;
const MOD_WIN: u32 = 0x8;

/// A shortcut as `RegisterHotKey` takes it, and as the menu writes it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Hotkey {
    pub modifiers: u32,
    pub key: u32,
    pub name: String,
}

impl Hotkey {
    /// Reads "Ctrl+Shift+V", in any case and with any spacing. A registered shortcut is taken from
    /// every other program, so a key that is typed with needs Ctrl, Alt or Win beside it.
    pub fn parse(text: &str) -> Result<Self, String> {
        let mut modifiers = 0;
        let mut key = None;
        for part in text.split('+').map(str::trim) {
            let modifier = match part.to_ascii_lowercase().as_str() {
                "" => return Err("a key is missing beside a +".into()),
                "ctrl" | "control" => MOD_CONTROL,
                "alt" => MOD_ALT,
                "shift" => MOD_SHIFT,
                "win" | "windows" | "super" => MOD_WIN,
                name => {
                    let found = key_code(name).ok_or_else(|| format!("unknown key {part}"))?;
                    if key.replace(found).is_some() {
                        return Err("more than one key".into());
                    }
                    continue;
                }
            };
            modifiers |= modifier;
        }
        let Some((key, key_name, typed)) = key else { return Err("no key beside the modifiers".into()) };
        if typed && modifiers & (MOD_CONTROL | MOD_ALT | MOD_WIN) == 0 {
            return Err(format!("{key_name} needs Ctrl, Alt or Win"));
        }
        let mut name = String::new();
        for (bit, label) in [(MOD_CONTROL, "Ctrl+"), (MOD_ALT, "Alt+"), (MOD_SHIFT, "Shift+"), (MOD_WIN, "Win+")] {
            if modifiers & bit != 0 {
                name.push_str(label);
            }
        }
        name.push_str(&key_name);
        Ok(Self { modifiers, key, name })
    }
}

/// A lower case key name's virtual key code, the name to show, and whether the key is one that
/// text and menus need. F12 is left out: Windows keeps it for debuggers.
fn key_code(name: &str) -> Option<(u32, String, bool)> {
    if let [c] = name.as_bytes()
        && c.is_ascii_alphanumeric()
    {
        let c = c.to_ascii_uppercase();
        return Some((c.into(), char::from(c).to_string(), true));
    }
    if let Some(digits) = name.strip_prefix('f')
        && let Ok(n @ (1..=11 | 13..=24)) = digits.parse::<u32>()
    {
        return Some((0x70 + n - 1, format!("F{n}"), false));
    }
    if let Some(digit) = name.strip_prefix("numpad")
        && let Ok(n @ 0..=9) = digit.parse::<u32>()
    {
        return Some((0x60 + n, format!("Numpad{n}"), true));
    }
    let (code, label, typed) = match name {
        "pause" => (0x13, "Pause", false),
        "scrolllock" => (0x91, "ScrollLock", false),
        "space" => (0x20, "Space", true),
        "pageup" => (0x21, "PageUp", true),
        "pagedown" => (0x22, "PageDown", true),
        "end" => (0x23, "End", true),
        "home" => (0x24, "Home", true),
        "insert" => (0x2D, "Insert", true),
        "delete" => (0x2E, "Delete", true),
        _ => return None,
    };
    Some((code, label.to_owned(), typed))
}

/// The shortcut the tray holds now. The calls to Windows are passed in, so tests take no shortcut
/// from the PC they run on.
#[derive(Debug, Default)]
pub struct Binding {
    wanted: Option<String>,
    held: bool,
    /// The menu's line about it: the shortcut, or why there is none.
    pub note: Option<String>,
}

impl Binding {
    /// Makes the shortcut the one the setting asks for; None or blank lets it go. One that could
    /// not be registered is tried again each time, since the program holding it may have closed.
    pub fn update(
        &mut self,
        wanted: Option<String>,
        register: impl FnOnce(&Hotkey) -> std::io::Result<()>,
        unregister: impl FnOnce(),
    ) {
        let wanted = wanted.filter(|w| !w.trim().is_empty());
        if self.held && wanted == self.wanted {
            return;
        }
        if std::mem::take(&mut self.held) {
            unregister();
        }
        let note = wanted.as_deref().map(|text| {
            let registered = Hotkey::parse(text)
                .and_then(|hotkey| register(&hotkey).map(|()| hotkey.name).map_err(|e| e.to_string()));
            match registered {
                Ok(name) => {
                    self.held = true;
                    format!("Push-to-talk key: {name}")
                }
                Err(error) => format!("Push-to-talk key {} not set: {error}", text.trim()),
            }
        });
        if note != self.note
            && !self.held
            && let Some(note) = &note
        {
            tracing::warn!("{note}");
        }
        self.wanted = wanted;
        self.note = note;
    }
}

#[cfg(windows)]
pub use imp::{register, unregister};

#[cfg(windows)]
mod imp {
    use windows_sys::Win32::Foundation::HWND;

    use super::Hotkey;

    const ID: i32 = 1;
    /// Holding the keys down starts one push, not one for every key repeat.
    const MOD_NOREPEAT: u32 = 0x4000;

    // Declared here because nothing else needs windows-sys' Win32_UI_Input_KeyboardAndMouse.
    #[link(name = "user32")]
    unsafe extern "system" {
        fn RegisterHotKey(window: HWND, id: i32, modifiers: u32, key: u32) -> i32;
        fn UnregisterHotKey(window: HWND, id: i32) -> i32;
    }

    /// Asks for WM_HOTKEY on the window. Only the window's own thread may call this.
    pub fn register(window: HWND, hotkey: &Hotkey) -> std::io::Result<()> {
        // SAFETY: takes no pointers besides the window, which Windows checks.
        match unsafe { RegisterHotKey(window, ID, hotkey.modifiers | MOD_NOREPEAT, hotkey.key) } {
            0 => Err(std::io::Error::last_os_error()),
            _ => Ok(()),
        }
    }

    pub fn unregister(window: HWND) {
        // SAFETY: as in register.
        unsafe { UnregisterHotKey(window, ID) };
    }
}

#[cfg(test)]
mod tests {
    use std::cell::RefCell;

    use super::*;

    #[test]
    fn a_shortcut_reads_in_any_case_order_and_spacing() {
        let hotkey = Hotkey::parse(" shift + CTRL+v ").unwrap();
        assert_eq!(hotkey, Hotkey { modifiers: MOD_CONTROL | MOD_SHIFT, key: 0x56, name: "Ctrl+Shift+V".into() });
        assert_eq!(Hotkey::parse("Win+Alt+Numpad5").unwrap().key, 0x65);
    }

    #[test]
    fn keys_nobody_types_with_need_no_modifier() {
        for (text, key) in [("F1", 0x70), ("f11", 0x7A), ("F13", 0x7C), ("F24", 0x87), ("Pause", 0x13)] {
            assert_eq!(Hotkey::parse(text).unwrap().key, key, "{text}");
        }
        for text in ["V", "Shift+V", "Space", "7", "Numpad1", "Shift+Home"] {
            assert!(Hotkey::parse(text).unwrap_err().contains("needs Ctrl, Alt or Win"), "{text}");
        }
    }

    #[test]
    fn what_is_not_a_shortcut_is_refused() {
        for text in ["", "Ctrl", "Ctrl+", "Ctrl++V", "Ctrl+A+B", "Ctrl+A+A", "F0", "F12", "F25", "Ctrl+é", "GamepadA"]
        {
            assert!(Hotkey::parse(text).is_err(), "{text}");
        }
    }

    /// Runs one update and returns the calls Windows would have had.
    fn update(binding: &mut Binding, wanted: Option<&str>, taken: bool) -> Vec<String> {
        let calls = RefCell::new(Vec::new());
        binding.update(
            wanted.map(str::to_owned),
            |hotkey| {
                calls.borrow_mut().push(hotkey.name.clone());
                if taken { Err(std::io::Error::other("already registered")) } else { Ok(()) }
            },
            || calls.borrow_mut().push("released".into()),
        );
        calls.into_inner()
    }

    #[test]
    fn a_held_shortcut_is_registered_once_and_released_when_it_changes() {
        let mut binding = Binding::default();
        assert_eq!(update(&mut binding, Some("Ctrl+V"), false), ["Ctrl+V"]);
        assert_eq!(binding.note.as_deref(), Some("Push-to-talk key: Ctrl+V"));
        assert!(update(&mut binding, Some("Ctrl+V"), false).is_empty());
        assert_eq!(update(&mut binding, Some("F9"), false), ["released", "F9"]);
        assert_eq!(update(&mut binding, None, false), ["released"]);
        assert_eq!(binding.note, None);
        assert!(update(&mut binding, Some("  "), false).is_empty());
        assert_eq!(binding.note, None);
    }

    #[test]
    fn a_shortcut_that_fails_says_why_and_is_tried_again() {
        let mut binding = Binding::default();
        assert_eq!(update(&mut binding, Some("F9"), true), ["F9"]);
        assert_eq!(binding.note.as_deref(), Some("Push-to-talk key F9 not set: already registered"));
        assert_eq!(update(&mut binding, Some("F9"), false), ["F9"]);
        assert_eq!(binding.note.as_deref(), Some("Push-to-talk key: F9"));

        assert_eq!(update(&mut binding, Some("V"), false), ["released"]);
        assert_eq!(binding.note.as_deref(), Some("Push-to-talk key V not set: V needs Ctrl, Alt or Win"));
    }
}
