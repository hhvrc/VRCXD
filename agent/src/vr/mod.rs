//! The original's VR process (Dotnet/Overlay/Cef/VRCXVRCef.cs ThreadLoop): joins SteamVR as a
//! background app while the settings and the game want it, says whether the headset is worn
//! (IsHmdAfk), keeps the device battery rows the wrist feed shows and draws the HMD and wrist
//! overlays. On Linux without SteamVR, `xr` can draw them through OpenXR instead.

pub mod hmd;
mod icons;
mod openvr;
pub mod svg;
mod system;
pub mod wrist;
#[cfg(target_os = "linux")]
mod xr;

use std::ffi::CStr;
use std::sync::{Arc, LazyLock, Mutex};
use std::time::{Duration, Instant};

use tokio::runtime::Handle;
use tokio::sync::watch;
use tracing::{info, warn};

use crate::game::GameStatus;
use crate::settings::Settings;

/// The original's GetVRDevices type column. Only the wrist panel reads it, so it stays an enum
/// rather than the original's strings.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DeviceKind {
    Headset,
    LeftController,
    RightController,
    Controller,
    Tracker,
    /// A base station.
    Base,
}

/// One tracked device as the original's GetVRDevices row: type, connected, charging, battery, tracking.
#[derive(Debug, Clone, PartialEq)]
pub struct Device {
    pub kind: DeviceKind,
    pub connected: bool,
    pub charging: bool,
    /// 0 to 100.
    pub battery: f32,
    pub tracking: &'static str,
}

static DEVICES: Mutex<Vec<Device>> = Mutex::new(Vec::new());
/// VRChat's log said it started in desktop mode (cleared by its OpenVR init line).
static GAME_NO_VR: LazyLock<watch::Sender<bool>> = LazyLock::new(|| watch::channel(false).0);

pub fn set_game_no_vr(no_vr: bool) {
    GAME_NO_VR.send_if_modified(|was| std::mem::replace(was, no_vr) != no_vr);
}

/// Whether VRChat is known to run in desktop mode.
pub fn game_no_vr() -> bool {
    *GAME_NO_VR.borrow()
}

/// The device rows, empty while OpenVR is off.
pub fn devices() -> Vec<Device> {
    DEVICES.lock().map(|d| d.clone()).unwrap_or_default()
}

/// The original's updateOpenVR condition for `active`.
pub fn wanted(settings: &Settings, game: GameStatus, no_vr: bool) -> bool {
    settings.open_vr && game.steamvr_running && ((game.running && !no_vr) || settings.open_vr_always)
}

/// Whether SteamVR is another process than the one joined. One that crashed sends no quit event and
/// may be back before the game watcher looks again, and a connection to the old one draws nothing.
fn restarted(joined: Option<u32>, running: Option<u32>) -> bool {
    running.is_some() && running != joined
}

/// AFK when the HMD's proximity sensor is not pressed.
pub fn hmd_afk(pressed: u64) -> bool {
    pressed & (1u64 << openvr::BUTTON_PROXIMITY_SENSOR) == 0
}

fn set_afk(game: &watch::Sender<GameStatus>, afk: bool) {
    game.send_if_modified(|status| std::mem::replace(&mut status.hmd_afk, afk) != afk);
}

/// What decides whether OpenVR runs (`wanted`), each as a watch channel, so that the thread can
/// sleep until one of them changes instead of looking every 100 ms.
struct Inputs {
    game: watch::Receiver<GameStatus>,
    settings: watch::Receiver<Settings>,
    no_vr: watch::Receiver<bool>,
}

impl Inputs {
    /// The settings, the game's status and whether VRChat is in desktop mode, marked as seen.
    fn read(&mut self) -> (Settings, GameStatus, bool) {
        (self.settings.borrow_and_update().clone(), *self.game.borrow_and_update(), *self.no_vr.borrow_and_update())
    }

    /// Blocks the thread until one of them changes after the last `read`. Their senders live as
    /// long as the agent does.
    fn wait(&mut self, runtime: &Handle) {
        runtime.block_on(async {
            tokio::select! {
                _ = self.game.changed() => {}
                _ = self.settings.changed() => {}
                _ = self.no_vr.changed() => {}
            }
        });
    }
}

/// Runs on its own thread for as long as the agent does: OpenVR calls block. While OpenVR is not
/// wanted the thread sleeps until the settings or the game change; `runtime` only wakes it.
pub fn run(game: Arc<watch::Sender<GameStatus>>, runtime: Handle) {
    let mut library: Option<&'static openvr::Library> = None;
    let mut tried_library = false;
    let mut session: Option<Session> = None;
    let mut next_init = Instant::now();
    let mut inputs = Inputs { game: game.subscribe(), settings: Settings::subscribe(), no_vr: GAME_NO_VR.subscribe() };
    #[cfg(target_os = "linux")]
    let mut openxr = xr::Host::new();
    let mut rest = true;
    loop {
        // Not while OpenXR shows something: the headset sets the pace of its frames.
        if std::mem::replace(&mut rest, true) {
            std::thread::sleep(Duration::from_millis(100));
        }
        let (settings, status, no_vr) = inputs.read();
        if !wanted(&settings, status, no_vr) {
            if session.take().is_some() {
                info!("OpenVR off");
                stopped(&game);
            }
            #[cfg(target_os = "linux")]
            openxr.stop(&game);
            inputs.wait(&runtime);
            continue;
        }
        #[cfg(target_os = "linux")]
        match openxr.turn(&settings, status, &game) {
            xr::Turn::OpenVr => {}
            turn => {
                // The setting was turned on, or SteamVR went, while OpenVR was in use.
                if session.take().is_some() {
                    info!("OpenVR off");
                }
                rest = turn == xr::Turn::Idle;
                continue;
            }
        }
        if session.as_ref().is_some_and(|s| restarted(s.server, status.vr_pid)) {
            info!("SteamVR was restarted; joining it again");
            session = None;
            stopped(&game);
        }
        if session.is_none() {
            if Instant::now() < next_init {
                continue;
            }
            next_init = Instant::now() + Duration::from_secs(5);
            if !tried_library {
                tried_library = true;
                library = openvr::Library::load().map(|l| &*Box::leak(Box::new(l)));
                if library.is_none() {
                    warn!("openvr_api was not found beside the agent; HMD AFK and the VR overlays are off");
                }
            }
            let Some(lib) = library else { continue };
            match lib.connect() {
                Ok(s) => {
                    info!("OpenVR on");
                    session = Some(Session {
                        system: s,
                        server: status.vr_pid,
                        hmd: HmdOverlay::default(),
                        wrist: WristOverlay::default(),
                    });
                }
                Err(e) => {
                    warn!("OpenVR would not start: error {e}");
                    continue;
                }
            }
        }
        let Some(Session { system: vr, hmd, wrist, .. }) = session.as_mut() else { continue };
        let mut quit = false;
        while let Some(event) = vr.poll_event() {
            if event.event_type == openvr::EVENT_QUIT {
                quit = true;
                break;
            }
        }
        if quit {
            info!("SteamVR is quitting");
            session = None;
            next_init = Instant::now() + Duration::from_secs(10);
            stopped(&game);
            continue;
        }
        let held = update_devices(vr, &game, &settings);
        hmd.frame(vr);
        wrist.frame(vr, &settings, held);
    }
}

/// A connection to SteamVR and the overlays made on it, which go with it when it ends.
struct Session {
    system: openvr::System<'static>,
    /// The SteamVR process joined (`GameStatus::vr_pid`).
    server: Option<u32>,
    hmd: HmdOverlay,
    wrist: WristOverlay,
}

/// One of the two overlays: its key, its handle once it is made, and whether it is shown.
struct OverlayHandle {
    key: &'static CStr,
    name: &'static str,
    handle: Option<u64>,
    visible: bool,
}

impl OverlayHandle {
    fn new(key: &'static CStr, name: &'static str) -> Self {
        Self { key, name, handle: None, visible: false }
    }

    /// The handle, the overlay made on first use as both of the original's were: 0.9 alpha, 1 m
    /// wide, no input, then `setup` for what only this one has.
    fn get(&mut self, overlay: &openvr::Overlay, setup: impl FnOnce(u64)) -> Option<u64> {
        if self.handle.is_none() {
            match overlay.find_or_create(self.key) {
                Ok(handle) => {
                    overlay.set_alpha(handle, 0.9);
                    overlay.set_width(handle, 1.0);
                    overlay.set_no_input(handle);
                    setup(handle);
                    self.handle = Some(handle);
                    self.visible = false;
                }
                Err(e) => warn!("the {} overlay could not be made: error {e}", self.name),
            }
        }
        self.handle
    }

    /// Shows or hides the overlay when that changes; nothing before it is made.
    fn set_visible(&mut self, overlay: &openvr::Overlay, show: bool) {
        if let Some(handle) = self.handle.filter(|_| show != self.visible) {
            if show {
                overlay.show(handle)
            } else {
                overlay.hide(handle)
            };
            self.visible = show;
        }
    }
}

/// The HMD overlay ("VRCX2"): 1 m wide, 1.5 m ahead and 0.3 m down, shown while it has toasts or HUD lines and
/// the dashboard is closed, as ProcessOverlay2 placed it.
struct HmdOverlay {
    overlay: OverlayHandle,
    has_content: bool,
    dashboard: bool,
}

impl Default for HmdOverlay {
    fn default() -> Self {
        Self { overlay: OverlayHandle::new(c"VRCX2", "HMD"), has_content: false, dashboard: false }
    }
}

const HMD_TRANSFORM: openvr::Matrix34 = [[1.0, 0.0, 0.0, 0.0], [0.0, 1.0, 0.0, -0.3], [0.0, 0.0, 1.0, -1.5]];

impl HmdOverlay {
    fn frame(&mut self, vr: &openvr::System<'_>) {
        let Some(overlay) = vr.overlay() else { return };
        let dashboard = overlay.dashboard_visible();
        let changes = hmd::take_changes(Instant::now());
        if changes.is_none() && dashboard == self.dashboard {
            return;
        }
        self.dashboard = dashboard;
        if let Some(frame) = changes {
            self.has_content = !frame.is_empty();
            if self.has_content {
                let Some(handle) = self.overlay.get(overlay, |handle| {
                    overlay.set_transform_relative(handle, 0, &HMD_TRANSFORM);
                }) else {
                    return;
                };
                if let Some(mut rgba) = svg::render(&hmd::frame_svg(&frame), hmd::SIZE, hmd::SIZE) {
                    overlay.set_raw(handle, &mut rgba, hmd::SIZE, hmd::SIZE);
                }
            }
        }
        self.overlay.set_visible(overlay, self.has_content && !dashboard);
    }
}

/// The wrist overlay ("VRCX1"): a quarter metre on the controller whose button is held, shown
/// for 10 s after it is let go, as ProcessOverlay1 did.
struct WristOverlay {
    overlay: OverlayHandle,
    until: Option<Instant>,
    drawn: Option<wrist::Live>,
}

impl Default for WristOverlay {
    fn default() -> Self {
        Self { overlay: OverlayHandle::new(c"VRCX1", "wrist"), until: None, drawn: None }
    }
}

/// Where the panel sits on each hand: the original's _translation and _rotation per side.
fn wrist_transform(left: bool) -> openvr::Matrix34 {
    use std::f32::consts::FRAC_PI_2;
    type M = [[f32; 4]; 4];
    let (t, r) = if left {
        ([-0.07, -0.05, 0.06], [FRAC_PI_2, FRAC_PI_2, -FRAC_PI_2])
    } else {
        ([0.07, -0.05, 0.06], [-FRAC_PI_2, -FRAC_PI_2, -FRAC_PI_2])
    };
    // System.Numerics row-vector matrices: scale, then X, Y and Z rotations, then translation.
    let mul =
        |a: M, b: M| -> M { std::array::from_fn(|i| std::array::from_fn(|j| (0..4).map(|k| a[i][k] * b[k][j]).sum())) };
    let (sx, cx) = r[0].sin_cos();
    let (sy, cy) = r[1].sin_cos();
    let (sz, cz) = r[2].sin_cos();
    let scale: M = [[0.25, 0.0, 0.0, 0.0], [0.0, 0.25, 0.0, 0.0], [0.0, 0.0, 0.25, 0.0], [0.0, 0.0, 0.0, 1.0]];
    let rx: M = [[1.0, 0.0, 0.0, 0.0], [0.0, cx, sx, 0.0], [0.0, -sx, cx, 0.0], [0.0, 0.0, 0.0, 1.0]];
    let ry: M = [[cy, 0.0, -sy, 0.0], [0.0, 1.0, 0.0, 0.0], [sy, 0.0, cy, 0.0], [0.0, 0.0, 0.0, 1.0]];
    let rz: M = [[cz, sz, 0.0, 0.0], [-sz, cz, 0.0, 0.0], [0.0, 0.0, 1.0, 0.0], [0.0, 0.0, 0.0, 1.0]];
    let tr: M = [[1.0, 0.0, 0.0, 0.0], [0.0, 1.0, 0.0, 0.0], [0.0, 0.0, 1.0, 0.0], [t[0], t[1], t[2], 1.0]];
    let m = mul(mul(mul(mul(scale, rx), ry), rz), tr);
    // HmdMatrix34 is the transpose: m0 = M11, m1 = M21, m3 = M41.
    std::array::from_fn(|row| std::array::from_fn(|col| m[col][row]))
}

/// The controller held for the wrist overlay, and which hand it is.
#[derive(Clone, Copy)]
struct Held {
    device: u32,
    left: bool,
}

/// The original's button check: menu (B/Y) when overlayMenuButton is on, else grip, which on
/// Oculus controllers is A/X.
fn wrist_button_held(settings: &Settings, oculus: bool, pressed: u64) -> bool {
    let mask = if settings.overlay_menu_button {
        2
    } else if oculus {
        128
    } else {
        4
    };
    pressed & mask != 0
}

/// overlayHand: 0 either, 1 left, 2 right.
fn wrist_hand_allowed(settings: &Settings, left: bool) -> bool {
    match settings.overlay_hand {
        1 => left,
        2 => !left,
        _ => true,
    }
}

/// How long the wrist panel stays after the button is let go, as the original's.
const WRIST_SHOWN_FOR: Duration = Duration::from_secs(10);

/// What the wrist panel shows beside the feed, as of now.
fn wrist_live(feed: &crate::proto::WristFeed) -> wrist::Live {
    let now = chrono::Local::now();
    wrist::Live {
        clock: now.format(if feed.hour12 { "%m/%d/%Y %I:%M:%S %p" } else { "%m/%d/%Y %H:%M:%S" }).to_string(),
        now_ms: now.timestamp_millis(),
        cpu: feed.cpu_usage.then(|| system::cpu_percent().round() as u32),
        pc_uptime_ms: if feed.pc_uptime { system::uptime().map(|u| u.as_millis() as i64) } else { None },
        playing: hmd::now_playing(now.timestamp_millis() as f64 / 1000.0),
        devices: devices(),
    }
}

impl WristOverlay {
    fn frame(&mut self, vr: &openvr::System<'_>, settings: &Settings, held: Option<Held>) {
        let Some(overlay) = vr.overlay() else { return };
        if !settings.wrist_overlay {
            self.overlay.set_visible(overlay, false);
            return;
        }
        let Some(handle) = self.overlay.get(overlay, |_| {}) else { return };
        let now = Instant::now();
        if let Some(held) = held {
            self.until = Some(now + WRIST_SHOWN_FOR);
            overlay.set_transform_relative(handle, held.device, &wrist_transform(held.left));
        }
        let show = !overlay.dashboard_visible() && self.until.is_some_and(|until| now <= until);
        if show {
            let (feed, changed) = wrist::feed();
            let live = wrist_live(&feed);
            if changed || self.drawn.as_ref() != Some(&live) {
                if let Some(mut rgba) = svg::render(&wrist::svg(&feed, &live), wrist::SIZE, wrist::SIZE) {
                    overlay.set_raw(handle, &mut rgba, wrist::SIZE, wrist::SIZE);
                }
                self.drawn = Some(live);
            }
        }
        self.overlay.set_visible(overlay, show);
    }
}

fn stopped(game: &watch::Sender<GameStatus>) {
    set_afk(game, false);
    hmd::clear();
    if let Ok(mut d) = DEVICES.lock() {
        d.clear();
    }
}

fn update_devices(vr: &openvr::System<'_>, game: &watch::Sender<GameStatus>, settings: &Settings) -> Option<Held> {
    let poses = vr.poses();
    let mut list = Vec::new();
    let mut held = None;
    for i in 0..openvr::MAX_DEVICES as u32 {
        let class = vr.device_class(i);
        let tracking = openvr::tracking_result_name(poses[i as usize].tracking_result);
        match class {
            openvr::CLASS_HMD => {
                // Fails while the SteamVR dashboard is open: the AFK state holds.
                let Some(state) = vr.controller_state(i) else { continue };
                set_afk(game, hmd_afk(state.pressed));
                // A headset with no battery has no row.
                let Some(battery) = vr.float_property(i, openvr::PROP_BATTERY_PERCENTAGE) else { continue };
                // Neither Virtual Desktop nor Steam Link reports charging.
                list.push(Device {
                    kind: DeviceKind::Headset,
                    connected: vr.is_connected(i),
                    charging: false,
                    battery: battery * 100.0,
                    tracking,
                });
            }
            openvr::CLASS_CONTROLLER | openvr::CLASS_TRACKER | openvr::CLASS_TRACKING_REFERENCE => {
                let battery = vr.float_property(i, openvr::PROP_BATTERY_PERCENTAGE).unwrap_or(1.0);
                let charging = vr.bool_property(i, openvr::PROP_IS_CHARGING).unwrap_or(false);
                let role = vr.controller_role(i);
                let left = role == openvr::ROLE_LEFT;
                if (left || role == openvr::ROLE_RIGHT) && wrist_hand_allowed(settings, left) {
                    let oculus = vr
                        .string_property(i, openvr::PROP_TRACKING_SYSTEM_NAME)
                        .is_some_and(|name| name.to_lowercase().contains("oculus"));
                    if vr.controller_state(i).is_some_and(|state| wrist_button_held(settings, oculus, state.pressed)) {
                        held = Some(Held { device: i, left });
                    }
                }
                let kind = match class {
                    openvr::CLASS_CONTROLLER => match role {
                        openvr::ROLE_LEFT => DeviceKind::LeftController,
                        openvr::ROLE_RIGHT => DeviceKind::RightController,
                        _ => DeviceKind::Controller,
                    },
                    openvr::CLASS_TRACKER => DeviceKind::Tracker,
                    _ => DeviceKind::Base,
                };
                list.push(Device { kind, connected: vr.is_connected(i), charging, battery: battery * 100.0, tracking });
            }
            _ => {}
        }
    }
    if let Ok(mut d) = DEVICES.lock() {
        *d = list;
    }
    held
}

#[cfg(test)]
mod tests {
    use super::*;

    // The overlay started SteamVR for a game that was started in desktop mode.
    #[test]
    fn upstream_83_openvr_runs_while_the_original_set_it_active() {
        let on = Settings { open_vr: true, ..Settings::default() };
        let vr_game = GameStatus { running: true, steamvr_running: true, ..GameStatus::default() };
        assert!(wanted(&on, vr_game, false));
        assert!(!wanted(&on, vr_game, true), "VRChat in desktop mode");
        assert!(!wanted(&Settings::default(), vr_game, false), "the setting is off");
        let closed = GameStatus { running: false, steamvr_running: true, ..GameStatus::default() };
        assert!(!wanted(&on, closed, false));
        assert!(wanted(&Settings { open_vr_always: true, ..on.clone() }, closed, false));
        assert!(
            !wanted(&Settings { open_vr_always: true, ..on }, GameStatus::default(), false),
            "SteamVR is not running"
        );
    }

    // After a crash of the graphics driver SteamVR was restarted, and the overlay stayed away until
    // the app was restarted as well.
    #[test]
    fn upstream_256_a_restarted_steamvr_is_joined_again() {
        assert!(restarted(Some(10), Some(11)));
        assert!(!restarted(Some(10), Some(10)));
        // Gone for now: `wanted` ends the session, and there is nothing to join yet.
        assert!(!restarted(Some(10), None));
    }

    /// Wakes `inputs.wait` on another thread with `change`, and gives back the inputs.
    fn woken_by(runtime: &tokio::runtime::Runtime, mut inputs: Inputs, change: impl FnOnce()) -> Inputs {
        let handle = runtime.handle().clone();
        let waiting = std::thread::spawn(move || {
            inputs.wait(&handle);
            inputs
        });
        std::thread::sleep(Duration::from_millis(200));
        assert!(!waiting.is_finished(), "nothing changed, so it sleeps");
        change();
        waiting.join().unwrap()
    }

    // The PC uptime on the wrist kept a timer busy with no SteamVR or VRChat running.
    #[test]
    fn upstream_743_the_thread_sleeps_until_the_settings_or_the_game_change() {
        let runtime = tokio::runtime::Builder::new_current_thread().build().unwrap();
        let vr_game = GameStatus { running: true, steamvr_running: true, ..GameStatus::default() };
        let (game, game_rx) = watch::channel(vr_game);
        let (settings, settings_rx) = watch::channel(Settings::default());
        let (no_vr, no_vr_rx) = watch::channel(false);
        let mut inputs = Inputs { game: game_rx, settings: settings_rx, no_vr: no_vr_rx };
        let is_wanted = |inputs: &mut Inputs| {
            let (settings, status, no_vr) = inputs.read();
            wanted(&settings, status, no_vr)
        };
        assert!(!is_wanted(&mut inputs));

        let mut inputs = woken_by(&runtime, inputs, || {
            settings.send_replace(Settings { open_vr: true, ..Settings::default() });
        });
        assert!(is_wanted(&mut inputs));
        let mut inputs = woken_by(&runtime, inputs, || {
            no_vr.send_replace(true);
        });
        assert!(!is_wanted(&mut inputs), "VRChat in desktop mode");
        let mut inputs = woken_by(&runtime, inputs, || {
            game.send_modify(|g| g.steamvr_running = false);
        });
        assert!(!is_wanted(&mut inputs));

        // A change between reading and waiting is not missed.
        game.send_modify(|g| g.steamvr_running = true);
        inputs.wait(runtime.handle());
        assert!(!is_wanted(&mut inputs), "still in desktop mode");
    }

    #[test]
    fn the_wrist_panel_sits_where_the_original_put_it() {
        let left = wrist_transform(true);
        // The translation column, and a quarter-metre scale on each axis.
        assert_eq!([left[0][3], left[1][3], left[2][3]], [-0.07, -0.05, 0.06]);
        for row in left {
            let len: f32 = row[..3].iter().map(|v| v * v).sum::<f32>().sqrt();
            assert!((len - 0.25).abs() < 1e-5);
        }
        assert_eq!(wrist_transform(false)[0][3], 0.07);
    }

    #[test]
    fn the_wrist_button_and_hand_follow_the_settings() {
        let grip = Settings::default();
        assert!(wrist_button_held(&grip, false, 4));
        assert!(!wrist_button_held(&grip, false, 2));
        assert!(wrist_button_held(&grip, true, 128), "A/X on Oculus");
        let menu = Settings { overlay_menu_button: true, overlay_hand: 1, ..Settings::default() };
        assert!(wrist_button_held(&menu, true, 2));
        assert!(wrist_hand_allowed(&menu, true) && !wrist_hand_allowed(&menu, false));
        assert!(wrist_hand_allowed(&grip, false));
    }

    #[test]
    fn the_proximity_sensor_says_whether_the_headset_is_worn() {
        assert!(hmd_afk(0));
        assert!(!hmd_afk(1 << 31));
        assert!(hmd_afk(1 << 2));
    }
}
