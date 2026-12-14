//! The few OpenVR calls the agent makes, through `openvr_api`'s C function tables (openvr_capi.h),
//! loaded at run time: the agent starts on PCs without SteamVR, and the original shipped the same
//! library beside its exe (Dotnet/libs/openvr_api.dll).

use std::ffi::{CStr, c_char, c_void};
use std::path::{Path, PathBuf};

/// `EVRApplicationType::VRApplication_Background`: never starts SteamVR, only joins it.
const APPLICATION_BACKGROUND: i32 = 3;

pub const MAX_DEVICES: usize = 64;

pub const CLASS_HMD: i32 = 1;
pub const CLASS_CONTROLLER: i32 = 2;
pub const CLASS_TRACKER: i32 = 3;
pub const CLASS_TRACKING_REFERENCE: i32 = 4;

pub const ROLE_LEFT: i32 = 1;
pub const ROLE_RIGHT: i32 = 2;

pub const PROP_TRACKING_SYSTEM_NAME: i32 = 1000;
pub const PROP_IS_CHARGING: i32 = 1011;
pub const PROP_BATTERY_PERCENTAGE: i32 = 1012;

pub const BUTTON_PROXIMITY_SENSOR: u32 = 31;
pub const EVENT_QUIT: u32 = 700;

/// `VREvent_t` on Windows and 64-bit unix: 12 bytes of header, then the 8-aligned 48-byte data union.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct Event {
    pub event_type: u32,
    pub device: u32,
    pub age: f32,
    _pad: u32,
    _data: [u64; 6],
}

/// `VRControllerState_t`.
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct ControllerState {
    pub packet: u32,
    pub pressed: u64,
    pub touched: u64,
    pub axis: [[f32; 2]; 5],
}

/// `TrackedDevicePose_t`.
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Pose {
    pub to_absolute: [[f32; 4]; 3],
    pub velocity: [f32; 3],
    pub angular_velocity: [f32; 3],
    pub tracking_result: i32,
    pub valid: bool,
    pub connected: bool,
}

const _: () = assert!(std::mem::size_of::<Event>() == 64);
const _: () = assert!(std::mem::size_of::<ControllerState>() == 64);
const _: () = assert!(std::mem::size_of::<Pose>() == 80);

/// `ETrackingResult` by name, as the original's device rows printed it.
pub fn tracking_result_name(result: i32) -> &'static str {
    match result {
        1 => "Uninitialized",
        100 => "Calibrating_InProgress",
        101 => "Calibrating_OutOfRange",
        200 => "Running_OK",
        201 => "Running_OutOfRange",
        300 => "Fallback_RotationOnly",
        _ => "",
    }
}

type InitFn = unsafe extern "C" fn(*mut i32, i32, *const c_char) -> u32;
type ShutdownFn = unsafe extern "C" fn();
type GetInterfaceFn = unsafe extern "C" fn(*const c_char, *mut i32) -> *mut c_void;

/// The loaded library. Dropping it does not unload it: OpenVR keeps threads of its own.
pub struct Library {
    init: InitFn,
    shutdown: ShutdownFn,
    get_interface: GetInterfaceFn,
}

#[cfg(windows)]
const LIBRARY: &str = "openvr_api.dll";
#[cfg(not(windows))]
const LIBRARY: &str = "libopenvr_api.so";

/// Beside the agent, as the original shipped it.
fn candidates() -> Vec<PathBuf> {
    let mut paths = Vec::new();
    if let Some(dir) = std::env::current_exe().ok().and_then(|p| p.parent().map(Path::to_path_buf)) {
        paths.push(dir.join(LIBRARY));
        paths.push(dir.join("libs").join(LIBRARY));
    }
    paths
}

impl Library {
    pub fn load() -> Option<Self> {
        candidates().into_iter().filter(|p| p.is_file()).find_map(|p| unsafe { Self::open(&p) })
    }

    #[cfg(windows)]
    unsafe fn open(path: &Path) -> Option<Self> {
        use windows_sys::Win32::System::LibraryLoader::{GetProcAddress, LoadLibraryW};
        let wide = crate::platform::wide(path);
        let module = unsafe { LoadLibraryW(wide.as_ptr()) };
        if module.is_null() {
            return None;
        }
        let symbol = |name: &CStr| unsafe { GetProcAddress(module, name.as_ptr().cast()) }.map(|f| f as *const c_void);
        unsafe {
            Self::from_symbols(
                symbol(c"VR_InitInternal2")?,
                symbol(c"VR_ShutdownInternal")?,
                symbol(c"VR_GetGenericInterface")?,
            )
        }
    }

    #[cfg(not(windows))]
    unsafe fn open(path: &Path) -> Option<Self> {
        use std::os::unix::ffi::OsStrExt;
        let name = std::ffi::CString::new(path.as_os_str().as_bytes()).ok()?;
        let module = unsafe { libc::dlopen(name.as_ptr(), libc::RTLD_NOW) };
        if module.is_null() {
            return None;
        }
        let symbol = |name: &CStr| {
            let f = unsafe { libc::dlsym(module, name.as_ptr()) };
            (!f.is_null()).then_some(f as *const c_void)
        };
        unsafe {
            Self::from_symbols(
                symbol(c"VR_InitInternal2")?,
                symbol(c"VR_ShutdownInternal")?,
                symbol(c"VR_GetGenericInterface")?,
            )
        }
    }

    unsafe fn from_symbols(init: *const c_void, shutdown: *const c_void, get_interface: *const c_void) -> Option<Self> {
        unsafe {
            Some(Self {
                init: std::mem::transmute::<*const c_void, InitFn>(init),
                shutdown: std::mem::transmute::<*const c_void, ShutdownFn>(shutdown),
                get_interface: std::mem::transmute::<*const c_void, GetInterfaceFn>(get_interface),
            })
        }
    }

    /// Joins a running SteamVR as a background application.
    pub fn connect(&self) -> Result<System<'_>, i32> {
        let mut error = 0;
        unsafe { (self.init)(&mut error, APPLICATION_BACKGROUND, std::ptr::null()) };
        if error != 0 {
            return Err(error);
        }
        // IVRSystem_023 added PollNextEventWithPoseAndOverlays before GetControllerState.
        let Some((table, controller_state)) =
            self.interface([(c"FnTable:IVRSystem_023", 30), (c"FnTable:IVRSystem_022", 29)])
        else {
            unsafe { (self.shutdown)() };
            return Err(-1);
        };
        let overlay = self
            .interface([(c"FnTable:IVROverlay_028", OVERLAY_028), (c"FnTable:IVROverlay_027", OVERLAY_027)])
            .map(|(table, at)| Overlay { table, at });
        Ok(System { library: self, table, controller_state, overlay })
    }

    /// The function table of the first of these interface versions SteamVR has, newest first, and
    /// what goes with that version.
    fn interface<T, const N: usize>(&self, versions: [(&CStr, T); N]) -> Option<(*const *const c_void, T)> {
        versions.into_iter().find_map(|(version, with)| {
            let mut error = 0;
            let table = unsafe { (self.get_interface)(version.as_ptr(), &mut error) };
            (error == 0 && !table.is_null()).then(|| (table.cast_const().cast(), with))
        })
    }
}

/// `HmdMatrix34_t`: rows of a 3x4 transform, translation in the last column.
pub type Matrix34 = [[f32; 4]; 3];

/// Where each `IVROverlay` call sits in its function table; _028 added two before DestroyOverlay's
/// neighbours, so the indices move.
#[derive(Clone, Copy)]
struct OverlayIndices {
    find: usize,
    create: usize,
    alpha: usize,
    width: usize,
    transform_relative: usize,
    show: usize,
    hide: usize,
    input_method: usize,
    raw: usize,
    dashboard_visible: usize,
}

const OVERLAY_028: OverlayIndices = OverlayIndices {
    find: 0,
    create: 1,
    alpha: 16,
    width: 22,
    transform_relative: 35,
    show: 43,
    hide: 44,
    input_method: 50,
    raw: 62,
    dashboard_visible: 68,
};
const OVERLAY_027: OverlayIndices = OverlayIndices {
    find: 0,
    create: 1,
    alpha: 15,
    width: 21,
    transform_relative: 34,
    show: 41,
    hide: 42,
    input_method: 48,
    raw: 60,
    dashboard_visible: 66,
};

/// An `IVROverlay` function table, valid while its `System` is.
pub struct Overlay {
    table: *const *const c_void,
    at: OverlayIndices,
}

/// An `IVRSystem` function table and the `IVROverlay` one, resolved once per connection; shutting
/// OpenVR down when dropped.
pub struct System<'a> {
    library: &'a Library,
    table: *const *const c_void,
    controller_state: usize,
    overlay: Option<Overlay>,
}

impl Drop for System<'_> {
    fn drop(&mut self) {
        unsafe { (self.library.shutdown)() };
    }
}

macro_rules! call {
    ($self:ident, $index:expr, fn($($arg:ty),*) -> $ret:ty, $($value:expr),*) => {{
        let f = unsafe { *$self.table.add($index) };
        let f: unsafe extern "system" fn($($arg),*) -> $ret = unsafe { std::mem::transmute(f) };
        unsafe { f($($value),*) }
    }};
}

impl System<'_> {
    pub fn overlay(&self) -> Option<&Overlay> {
        self.overlay.as_ref()
    }

    pub fn poses(&self) -> [Pose; MAX_DEVICES] {
        let mut poses = [Pose::default(); MAX_DEVICES];
        // TrackingUniverseStanding
        call!(self, 10, fn(i32, f32, *mut Pose, u32) -> (), 1, 0.0, poses.as_mut_ptr(), MAX_DEVICES as u32);
        poses
    }

    pub fn controller_role(&self, device: u32) -> i32 {
        call!(self, 17, fn(u32) -> i32, device)
    }

    pub fn device_class(&self, device: u32) -> i32 {
        call!(self, 18, fn(u32) -> i32, device)
    }

    pub fn is_connected(&self, device: u32) -> bool {
        call!(self, 19, fn(u32) -> bool, device)
    }

    pub fn bool_property(&self, device: u32, prop: i32) -> Option<bool> {
        let mut error = 0;
        let value = call!(self, 20, fn(u32, i32, *mut i32) -> bool, device, prop, &mut error);
        (error == 0).then_some(value)
    }

    pub fn float_property(&self, device: u32, prop: i32) -> Option<f32> {
        let mut error = 0;
        let value = call!(self, 21, fn(u32, i32, *mut i32) -> f32, device, prop, &mut error);
        (error == 0).then_some(value)
    }

    pub fn string_property(&self, device: u32, prop: i32) -> Option<String> {
        let mut error = 0;
        let mut buffer = [0u8; 256];
        let len = call!(
            self,
            23,
            fn(u32, i32, *mut u8, u32, *mut i32) -> u32,
            device,
            prop,
            buffer.as_mut_ptr(),
            buffer.len() as u32,
            &mut error
        );
        let end = (len as usize).saturating_sub(1).min(buffer.len());
        (error == 0).then(|| String::from_utf8_lossy(&buffer[..end]).into_owned())
    }

    pub fn poll_event(&self) -> Option<Event> {
        let mut event = Event { event_type: 0, device: 0, age: 0.0, _pad: 0, _data: [0; 6] };
        let got = call!(self, 25, fn(*mut Event, u32) -> bool, &mut event, std::mem::size_of::<Event>() as u32);
        got.then_some(event)
    }

    /// False while the SteamVR dashboard is open, as the original noted.
    pub fn controller_state(&self, device: u32) -> Option<ControllerState> {
        let mut state = ControllerState::default();
        let ok = call!(
            self,
            self.controller_state,
            fn(u32, *mut ControllerState, u32) -> bool,
            device,
            &mut state,
            std::mem::size_of::<ControllerState>() as u32
        );
        ok.then_some(state)
    }
}

impl Overlay {
    /// The overlay with this key, made if it is not there yet.
    pub fn find_or_create(&self, key: &CStr) -> Result<u64, i32> {
        let mut handle = 0u64;
        let error = call!(self, self.at.find, fn(*const c_char, *mut u64) -> i32, key.as_ptr(), &mut handle);
        if error == 0 {
            return Ok(handle);
        }
        let error = call!(
            self,
            self.at.create,
            fn(*const c_char, *const c_char, *mut u64) -> i32,
            key.as_ptr(),
            key.as_ptr(),
            &mut handle
        );
        if error == 0 { Ok(handle) } else { Err(error) }
    }

    pub fn set_alpha(&self, handle: u64, alpha: f32) -> i32 {
        call!(self, self.at.alpha, fn(u64, f32) -> i32, handle, alpha)
    }

    pub fn set_width(&self, handle: u64, meters: f32) -> i32 {
        call!(self, self.at.width, fn(u64, f32) -> i32, handle, meters)
    }

    /// No input: the overlays only show.
    pub fn set_no_input(&self, handle: u64) -> i32 {
        call!(self, self.at.input_method, fn(u64, i32) -> i32, handle, 0)
    }

    pub fn set_transform_relative(&self, handle: u64, device: u32, transform: &Matrix34) -> i32 {
        call!(self, self.at.transform_relative, fn(u64, u32, *const Matrix34) -> i32, handle, device, transform)
    }

    pub fn show(&self, handle: u64) -> i32 {
        call!(self, self.at.show, fn(u64) -> i32, handle)
    }

    pub fn hide(&self, handle: u64) -> i32 {
        call!(self, self.at.hide, fn(u64) -> i32, handle)
    }

    /// Straight (not premultiplied) RGBA, row by row.
    pub fn set_raw(&self, handle: u64, rgba: &mut [u8], width: u32, height: u32) -> i32 {
        call!(
            self,
            self.at.raw,
            fn(u64, *mut c_void, u32, u32, u32) -> i32,
            handle,
            rgba.as_mut_ptr().cast(),
            width,
            height,
            4
        )
    }

    pub fn dashboard_visible(&self) -> bool {
        call!(self, self.at.dashboard_visible, fn() -> bool,)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    // The SteamVR overlay came to Linux, which needs that platform's library shipped with it.
    #[test]
    fn upstream_1299_the_shipped_library_has_the_entry_points() {
        // Loads only: connecting would join this PC's SteamVR.
        let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("assets").join(LIBRARY);
        assert!(unsafe { Library::open(&path) }.is_some(), "{}", path.display());
        assert_eq!(tracking_result_name(200), "Running_OK");
    }

    // A stand-in for openvr_api: which interface versions it offers, and what it was asked, per
    // test thread.
    thread_local! {
        static OFFERED: std::cell::RefCell<Vec<&'static CStr>> = const { std::cell::RefCell::new(Vec::new()) };
        static ASKED: std::cell::RefCell<Vec<String>> = const { std::cell::RefCell::new(Vec::new()) };
        static SHUT_DOWN: std::cell::Cell<u32> = const { std::cell::Cell::new(0) };
    }
    static TABLE: [usize; 1] = [0];

    unsafe extern "C" fn fake_init(error: *mut i32, _: i32, _: *const c_char) -> u32 {
        unsafe { *error = 0 };
        1
    }
    unsafe extern "C" fn fake_shutdown() {
        SHUT_DOWN.with(|n| n.set(n.get() + 1));
    }
    unsafe extern "C" fn fake_get_interface(name: *const c_char, error: *mut i32) -> *mut c_void {
        let name = unsafe { CStr::from_ptr(name) };
        ASKED.with(|a| a.borrow_mut().push(name.to_string_lossy().into_owned()));
        if OFFERED.with(|o| o.borrow().contains(&name)) {
            unsafe { *error = 0 };
            TABLE.as_ptr().cast_mut().cast()
        } else {
            unsafe { *error = 105 };
            std::ptr::null_mut()
        }
    }

    fn fake(offered: &[&'static CStr]) -> Library {
        OFFERED.with(|o| *o.borrow_mut() = offered.to_vec());
        ASKED.with(|a| a.borrow_mut().clear());
        unsafe {
            Library::from_symbols(
                fake_init as *const c_void,
                fake_shutdown as *const c_void,
                fake_get_interface as *const c_void,
            )
        }
        .unwrap()
    }

    // Users who kept an older SteamVR lost the overlay when only its newest interfaces were asked
    // for. It connects through the older ones.
    #[test]
    fn upstream_1517_a_steamvr_without_the_newest_interfaces_is_still_connected() {
        let library = fake(&[c"FnTable:IVRSystem_022", c"FnTable:IVROverlay_027"]);
        let system = library.connect().expect("connects");
        assert_eq!(system.controller_state, 29);
        let overlay = system.overlay().expect("the overlay table");
        assert_eq!(overlay.at.alpha, OVERLAY_027.alpha);
        // Asking for the overlay again does not go back to openvr_api.
        assert!(system.overlay().is_some());
        let asked = ASKED.with(|a| a.borrow().clone());
        assert_eq!(
            asked,
            ["FnTable:IVRSystem_023", "FnTable:IVRSystem_022", "FnTable:IVROverlay_028", "FnTable:IVROverlay_027"]
        );
        drop(system);
        assert_eq!(SHUT_DOWN.with(std::cell::Cell::get), 1);

        let library = fake(&[c"FnTable:IVRSystem_023", c"FnTable:IVROverlay_028"]);
        let system = library.connect().expect("connects");
        assert_eq!(system.controller_state, 30);
        assert_eq!(system.overlay().expect("the overlay table").at.alpha, OVERLAY_028.alpha);
    }

    #[test]
    fn without_an_overlay_interface_the_system_still_connects_and_without_a_system_it_shuts_down() {
        let library = fake(&[c"FnTable:IVRSystem_023"]);
        let system = library.connect().expect("connects");
        assert!(system.overlay().is_none());
        drop(system);

        SHUT_DOWN.with(|n| n.set(0));
        let library = fake(&[c"FnTable:IVROverlay_028"]);
        assert_eq!(library.connect().err(), Some(-1));
        assert_eq!(SHUT_DOWN.with(std::cell::Cell::get), 1);
    }

    thread_local! {
        static BATTERY: std::cell::Cell<Option<f32>> = const { std::cell::Cell::new(None) };
        static SYSTEM_TABLE: std::cell::Cell<*const c_void> = const { std::cell::Cell::new(std::ptr::null()) };
    }
    // An IVRSystem with a headset in it and nothing else.
    unsafe extern "system" fn fake_poses(_: i32, _: f32, poses: *mut Pose, _: u32) {
        unsafe { (*poses).tracking_result = 200 };
    }
    unsafe extern "system" fn fake_role(_: u32) -> i32 {
        0
    }
    unsafe extern "system" fn fake_class(device: u32) -> i32 {
        if device == 0 { CLASS_HMD } else { 0 }
    }
    unsafe extern "system" fn fake_connected(_: u32) -> bool {
        true
    }
    unsafe extern "system" fn fake_float(_: u32, _: i32, error: *mut i32) -> f32 {
        let battery = BATTERY.with(std::cell::Cell::get);
        unsafe { *error = i32::from(battery.is_none()) };
        battery.unwrap_or_default()
    }
    unsafe extern "system" fn fake_state(_: u32, _: *mut ControllerState, _: u32) -> bool {
        true
    }
    unsafe extern "C" fn fake_system_interface(name: *const c_char, error: *mut i32) -> *mut c_void {
        let found = unsafe { CStr::from_ptr(name) } == c"FnTable:IVRSystem_023";
        unsafe { *error = if found { 0 } else { 105 } };
        if found { SYSTEM_TABLE.with(std::cell::Cell::get).cast_mut() } else { std::ptr::null_mut() }
    }

    // A wireless headset's battery was not among the wrist overlay's devices.
    #[test]
    fn upstream_741_742_a_headsets_battery_is_on_the_wrist() {
        let mut table = [std::ptr::null::<c_void>(); 31];
        table[10] = fake_poses as *const c_void;
        table[17] = fake_role as *const c_void;
        table[18] = fake_class as *const c_void;
        table[19] = fake_connected as *const c_void;
        table[21] = fake_float as *const c_void;
        table[30] = fake_state as *const c_void;
        let table = Box::leak(Box::new(table));
        SYSTEM_TABLE.with(|t| t.set(table.as_ptr().cast()));
        let library = unsafe {
            Library::from_symbols(
                fake_init as *const c_void,
                fake_shutdown as *const c_void,
                fake_system_interface as *const c_void,
            )
        }
        .unwrap();
        let system = library.connect().expect("connects");
        let (game, _) = tokio::sync::watch::channel(crate::game::GameStatus::default());
        let settings = crate::settings::Settings::default();

        BATTERY.with(|b| b.set(Some(0.72)));
        crate::vr::update_devices(&system, &game, &settings);
        let devices = crate::vr::devices();
        assert_eq!(devices.len(), 1);
        assert_eq!((devices[0].kind, devices[0].battery.round()), (crate::vr::DeviceKind::Headset, 72.0));
        let live = crate::vr::wrist::Live { devices, ..Default::default() };
        let svg = crate::vr::wrist::svg(&crate::proto::WristFeed::default(), &live);
        assert!(svg.contains(">72%</text>"), "{svg}");

        // A headset on a cable has no battery, and no row.
        BATTERY.with(|b| b.set(None));
        crate::vr::update_devices(&system, &game, &settings);
        assert!(crate::vr::devices().is_empty());
    }
}
