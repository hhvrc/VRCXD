//! The overlays without SteamVR (upstream #1545): on Linux, Monado and WiVRn draw a second
//! program's panels over the game through OpenXR's `XR_EXTX_overlay`. It is a session of the
//! agent's own beside the game's; nothing is put into the game. The original has only the SteamVR
//! overlay. No runtime VRChat uses on Windows has the extension, so there SteamVR stays the way.
//!
//! The extension is provisional, so this is off until the PC's settings ask for it
//! (`setup --openxr-overlay true`), and SteamVR goes before it whenever it runs. It joins a runtime
//! that is running and never starts or chooses one.

mod runtime;
mod vulkan;

use std::time::{Duration, Instant};

use ash::vk::{self, Handle};
use openxr as xr;
use openxr::sys::Handle as _;
use tokio::sync::watch;
use tracing::{info, warn};

use super::openvr::Matrix34;
use super::{HMD_TRANSFORM, WRIST_SHOWN_FOR, hmd, svg, wrist, wrist_hand_allowed, wrist_live, wrist_transform};
use crate::game::GameStatus;
use crate::settings::Settings;

/// How often the settings and the running programs are looked at, and a failed start is tried again.
const LOOK_EVERY: Duration = Duration::from_secs(5);
/// The original's SetOverlayAlpha on both overlays.
const ALPHA: f32 = 0.9;
/// Where the overlay goes among other overlay programs (WayVR's own panels): behind them.
const PLACEMENT: u32 = 1;

/// Whether OpenXR draws the overlays: asked for, and no SteamVR to draw them on.
fn wanted(asked: bool, processes: &[(u32, String)]) -> bool {
    asked && !processes.iter().any(|(_, name)| name == "vrserver")
}

/// What a turn of the VR thread's loop came to.
#[derive(Debug, PartialEq, Eq)]
pub enum Turn {
    /// The overlays are OpenVR's to draw.
    OpenVr,
    /// Nothing shows: the thread may rest before the next turn.
    Idle,
    /// Something shows, and the headset's own pace held this turn back.
    Showing,
}

/// The OpenXR session while there is one, and when to look for one again.
pub struct Host {
    session: Option<(Session, Option<u32>)>,
    ours: bool,
    next_look: Instant,
    /// The last failure logged, so that one that repeats every few seconds is logged once.
    failure: String,
}

impl Host {
    pub fn new() -> Self {
        Self { session: None, ours: false, next_look: Instant::now(), failure: String::new() }
    }

    /// Ends the session.
    pub fn stop(&mut self, game: &watch::Sender<GameStatus>) {
        self.next_look = Instant::now();
        if self.session.take().is_some() {
            info!("OpenXR overlay off");
            super::stopped(game);
        }
    }

    fn fail(&mut self, error: String, game: &watch::Sender<GameStatus>) {
        self.stop(game);
        self.next_look = Instant::now() + LOOK_EVERY;
        if self.failure != error {
            warn!("no OpenXR overlay: {error}");
            self.failure = error;
        }
    }

    pub fn turn(&mut self, settings: &Settings, status: GameStatus, game: &watch::Sender<GameStatus>) -> Turn {
        if self.session.as_ref().is_some_and(|(_, server)| super::restarted(*server, status.vr_pid)) {
            info!("the OpenXR runtime was restarted; joining it again");
            self.stop(game);
        }
        let look = Instant::now() >= self.next_look;
        if look {
            self.next_look = Instant::now() + LOOK_EVERY;
            self.ours = wanted(crate::config::Config::load().openxr_overlay, &crate::platform::process_names());
        }
        if !self.ours {
            if self.session.is_some() {
                self.stop(game);
            }
            return Turn::OpenVr;
        }
        if self.session.is_none() {
            if !look {
                return Turn::Idle;
            }
            match Session::connect() {
                Ok(session) => {
                    self.failure.clear();
                    self.session = Some((session, status.vr_pid));
                }
                Err(e) => {
                    self.fail(e, game);
                    return Turn::Idle;
                }
            }
        }
        let Some((session, _)) = self.session.as_mut() else { return Turn::Idle };
        match session.frame(settings, |afk| super::set_afk(game, afk)) {
            Ok(true) => Turn::Showing,
            Ok(false) => Turn::Idle,
            Err(e) => {
                self.fail(e, game);
                Turn::Idle
            }
        }
    }
}

/// The two buttons that may call the wrist up, on each controller OpenXR's core names: the menu
/// button (B/Y), and the grip (A/X on Oculus), as `wrist_button_held` has them for OpenVR. Each is
/// the left hand's input and the right's. The simple controller has only a menu button to spare.
const BINDINGS: [(&str, [&str; 2], [&str; 2]); 5] = [
    ("/interaction_profiles/khr/simple_controller", ["menu/click"; 2], ["menu/click"; 2]),
    ("/interaction_profiles/oculus/touch_controller", ["y/click", "b/click"], ["x/click", "a/click"]),
    ("/interaction_profiles/valve/index_controller", ["b/click"; 2], ["squeeze/force"; 2]),
    ("/interaction_profiles/htc/vive_controller", ["menu/click"; 2], ["squeeze/click"; 2]),
    ("/interaction_profiles/microsoft/motion_controller", ["menu/click"; 2], ["squeeze/click"; 2]),
];

/// A panel's place as OpenXR has it, and its width in metres, from the OpenVR transform: a turn, a
/// move and one scale on every axis.
fn quad(m: &Matrix34) -> (xr::Posef, f32) {
    let width = m.iter().map(|row| row[0] * row[0]).sum::<f32>().sqrt();
    let r = m.map(|row| [row[0] / width, row[1] / width, row[2] / width]);
    // The largest part first, so that nothing is divided by a number near zero.
    let squares = [
        1.0 + r[0][0] - r[1][1] - r[2][2],
        1.0 - r[0][0] + r[1][1] - r[2][2],
        1.0 - r[0][0] - r[1][1] + r[2][2],
        1.0 + r[0][0] + r[1][1] + r[2][2],
    ];
    let largest = (0..4).max_by(|&a, &b| squares[a].total_cmp(&squares[b])).unwrap_or(3);
    let big = squares[largest].sqrt() / 2.0;
    let sum = |a: usize, b: usize| (r[a][b] + r[b][a]) / (4.0 * big);
    let difference = |a: usize, b: usize| (r[a][b] - r[b][a]) / (4.0 * big);
    let (x, y, z, w) = match largest {
        0 => (big, sum(0, 1), sum(0, 2), difference(2, 1)),
        1 => (sum(0, 1), big, sum(1, 2), difference(0, 2)),
        2 => (sum(0, 2), sum(1, 2), big, difference(1, 0)),
        _ => (difference(2, 1), difference(0, 2), difference(1, 0), big),
    };
    let position = xr::Vector3f { x: m[0][3], y: m[1][3], z: m[2][3] };
    (xr::Posef { orientation: xr::Quaternionf { x, y, z, w }, position }, width)
}

/// `inner`, given relative to `outer`, in the space `outer` is in.
fn within(outer: xr::Posef, inner: xr::Posef) -> xr::Posef {
    let (a, b, p) = (outer.orientation, inner.orientation, inner.position);
    let orientation = xr::Quaternionf {
        x: a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
        y: a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
        z: a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
        w: a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z,
    };
    // p + 2w(v x p) + 2v x (v x p), with v the vector part.
    let cross =
        |u: [f32; 3], v: [f32; 3]| [u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0]];
    let v = [a.x, a.y, a.z];
    let t = cross(v, [p.x, p.y, p.z]).map(|c| 2.0 * c);
    let u = cross(v, t);
    let o = outer.position;
    let position = xr::Vector3f {
        x: o.x + p.x + a.w * t[0] + u[0],
        y: o.y + p.y + a.w * t[1] + u[1],
        z: o.z + p.z + a.w * t[2] + u[2],
    };
    xr::Posef { orientation, position }
}

/// OpenVR's overlay alpha, which a quad layer does not have: put into the picture.
fn fade(rgba: &mut [u8]) {
    for px in rgba.as_chunks_mut::<4>().0 {
        px[3] = (f32::from(px[3]) * ALPHA).round() as u8;
    }
}

/// `svg::render`'s bytes: RGBA, in sRGB.
const FORMAT: u32 = vk::Format::R8G8B8A8_SRGB.as_raw() as u32;

fn at(what: &'static str) -> impl Fn(xr::sys::Result) -> String {
    move |e| format!("could not {what}: {e}")
}

/// A square picture the runtime shows.
struct Panel {
    swapchain: xr::Swapchain<xr::Vulkan>,
    images: Vec<vk::Image>,
    size: u32,
}

impl Panel {
    fn new(session: &xr::Session<xr::Vulkan>, size: u32) -> xr::Result<Self> {
        let swapchain = session.create_swapchain(&xr::SwapchainCreateInfo {
            create_flags: xr::SwapchainCreateFlags::EMPTY,
            usage_flags: xr::SwapchainUsageFlags::TRANSFER_DST
                | xr::SwapchainUsageFlags::COLOR_ATTACHMENT
                | xr::SwapchainUsageFlags::SAMPLED,
            format: FORMAT,
            sample_count: 1,
            width: size,
            height: size,
            face_count: 1,
            array_size: 1,
            mip_count: 1,
        })?;
        let images = swapchain.enumerate_images()?.into_iter().map(vk::Image::from_raw).collect();
        Ok(Self { swapchain, images, size })
    }

    /// Draws the SVG as the picture shown from now on. One that does not render keeps the last.
    fn draw(&mut self, gpu: &vulkan::Gpu, svg: &str) -> Result<(), String> {
        let Some(mut rgba) = svg::render(svg, self.size, self.size) else { return Ok(()) };
        fade(&mut rgba);
        let index = self.swapchain.acquire_image().map_err(at("acquire a picture"))?;
        self.swapchain.wait_image(xr::Duration::INFINITE).map_err(at("wait for a picture"))?;
        // SAFETY: acquired and waited for just above, from a swapchain made with these uses and this
        // size on `gpu`'s device.
        unsafe { gpu.upload(self.images[index as usize], self.size, &rgba) }?;
        self.swapchain.release_image().map_err(at("release a picture"))
    }

    fn layer<'a>(
        &'a self,
        space: &'a xr::Space,
        (pose, width): (xr::Posef, f32),
    ) -> xr::CompositionLayerQuad<'a, xr::Vulkan> {
        let extent = xr::Extent2Di { width: self.size as i32, height: self.size as i32 };
        xr::CompositionLayerQuad::new()
            .layer_flags(
                xr::CompositionLayerFlags::BLEND_TEXTURE_SOURCE_ALPHA
                    | xr::CompositionLayerFlags::UNPREMULTIPLIED_ALPHA,
            )
            .space(space)
            .eye_visibility(xr::EyeVisibility::BOTH)
            .sub_image(
                xr::SwapchainSubImage::new()
                    .swapchain(&self.swapchain)
                    .image_rect(xr::Rect2Di { offset: xr::Offset2Di::default(), extent }),
            )
            .pose(pose)
            .size(xr::Extent2Df { width, height: width })
    }
}

/// One hand's controller: what to ask its buttons as, where it is and which way it points.
struct Hand {
    path: xr::Path,
    grip: xr::Space,
    aim: xr::Space,
}

/// The controllers' actions, the left hand first.
struct Input {
    set: xr::ActionSet,
    menu: xr::Action<bool>,
    grip: xr::Action<bool>,
    hands: [Hand; 2],
}

impl Input {
    fn new(instance: &xr::Instance, session: &xr::Session<xr::Vulkan>) -> xr::Result<Self> {
        let set = instance.create_action_set("vrcxd", "VRCXD", 0)?;
        let paths = [instance.string_to_path(xr::USER_HAND_LEFT)?, instance.string_to_path(xr::USER_HAND_RIGHT)?];
        let menu = set.create_action::<bool>("wrist_menu", "Show the wrist overlay (menu)", &paths)?;
        let grip = set.create_action::<bool>("wrist_grip", "Show the wrist overlay (grip)", &paths)?;
        let grip_pose = set.create_action::<xr::Posef>("grip_pose", "Hand", &paths)?;
        let aim_pose = set.create_action::<xr::Posef>("aim_pose", "Pointing", &paths)?;
        for (profile, menu_inputs, grip_inputs) in BINDINGS {
            let mut bindings = Vec::new();
            for (hand, side) in ["left", "right"].into_iter().enumerate() {
                let path = |input: &str| instance.string_to_path(&format!("/user/hand/{side}/input/{input}"));
                bindings.push(xr::Binding::new(&menu, path(menu_inputs[hand])?));
                bindings.push(xr::Binding::new(&grip, path(grip_inputs[hand])?));
                bindings.push(xr::Binding::new(&grip_pose, path("grip/pose")?));
                bindings.push(xr::Binding::new(&aim_pose, path("aim/pose")?));
            }
            // The other controllers still work when the runtime does not know one.
            let path = instance.string_to_path(profile)?;
            if let Err(e) = instance.suggest_interaction_profile_bindings(path, &bindings) {
                warn!("OpenXR: {profile} is not usable for the wrist overlay: {e}");
            }
        }
        session.attach_action_sets(&[&set])?;
        let hand = |path: xr::Path| -> xr::Result<Hand> {
            Ok(Hand {
                path,
                grip: grip_pose.create_space(session, path, xr::Posef::IDENTITY)?,
                aim: aim_pose.create_space(session, path, xr::Posef::IDENTITY)?,
            })
        };
        Ok(Self { hands: [hand(paths[0])?, hand(paths[1])?], set, menu, grip })
    }

    /// The hand whose button is held, 0 for the left.
    fn held(&self, session: &xr::Session<xr::Vulkan>, settings: &Settings) -> xr::Result<Option<usize>> {
        session.sync_actions(&[(&self.set).into()])?;
        let action = if settings.overlay_menu_button { &self.menu } else { &self.grip };
        let mut held = None;
        for (i, hand) in self.hands.iter().enumerate() {
            if wrist_hand_allowed(settings, i == 0) && action.state(session, hand.path)?.current_state {
                held = Some(i);
            }
        }
        Ok(held)
    }

    /// Where a controller is, as near as OpenXR has it to OpenVR's device pose: at the hand, turned
    /// the way it points. None while it is not tracked.
    fn pose(&self, hand: usize, base: &xr::Space, time: xr::Time) -> xr::Result<Option<xr::Posef>> {
        let hand = &self.hands[hand];
        let (grip, aim) = (hand.grip.locate(base, time)?, hand.aim.locate(base, time)?);
        let tracked = grip.location_flags.contains(xr::SpaceLocationFlags::POSITION_VALID)
            && aim.location_flags.contains(xr::SpaceLocationFlags::ORIENTATION_VALID);
        Ok(tracked.then_some(xr::Posef { orientation: aim.pose.orientation, position: grip.pose.position }))
    }
}

/// The agent's overlay session. The fields drop in this order: everything of the session before the
/// session, and the Vulkan device it was made on last.
struct Session {
    hmd: Panel,
    wrist: Panel,
    input: Input,
    /// The head.
    view: xr::Space,
    /// The room.
    local: xr::Space,
    stream: xr::FrameStream<xr::Vulkan>,
    waiter: xr::FrameWaiter,
    session: xr::Session<xr::Vulkan>,
    instance: xr::Instance,
    gpu: vulkan::Gpu,
    blend: xr::EnvironmentBlendMode,
    /// Between the runtime's "ready" and "stopping": frames may be sent.
    running: bool,
    /// The HMD panel has toasts or HUD lines on it.
    has_content: bool,
    /// The hand the wrist panel is on, and until when.
    wrist_on: Option<(usize, Instant)>,
    drawn: Option<wrist::Live>,
}

impl Session {
    fn connect() -> Result<Self, String> {
        let entry = runtime::open()?;
        let offered = entry.enumerate_extensions().map_err(at("list the runtime's extensions"))?;
        // Asked before an instance is made: making one starts some runtimes, SteamVR's among them.
        if !offered.extx_overlay || !offered.khr_vulkan_enable2 {
            return Err("the active OpenXR runtime has no overlays for other programs (XR_EXTX_overlay)".into());
        }
        let mut extensions = xr::ExtensionSet::default();
        extensions.extx_overlay = true;
        extensions.khr_vulkan_enable2 = true;
        extensions.ext_user_presence = offered.ext_user_presence;
        let app = xr::ApplicationInfo {
            application_name: "VRCXD",
            application_version: 0,
            engine_name: "VRCXD",
            engine_version: 0,
            api_version: xr::Version::new(1, 0, 34),
        };
        let instance = entry.create_instance(&app, &extensions, &[], &()).map_err(at("join the OpenXR runtime"))?;
        let system = instance.system(xr::FormFactor::HEAD_MOUNTED_DISPLAY).map_err(at("find a headset"))?;
        let blend = instance
            .enumerate_environment_blend_modes(system, xr::ViewConfigurationType::PRIMARY_STEREO)
            .map_err(at("list the blend modes"))?
            .first()
            .copied()
            .unwrap_or(xr::EnvironmentBlendMode::OPAQUE);
        let gpu = vulkan::Gpu::new(&instance, system, (hmd::SIZE * hmd::SIZE * 4) as usize)?;
        let handle = overlay_session(&instance, system, &gpu).map_err(at("make an overlay session"))?;
        // SAFETY: the session was just made from this instance for Vulkan and is outside a frame.
        // `gpu` outlives it: a field below it in `Self`, and declared before it here.
        let (session, waiter, stream) = unsafe { xr::Session::from_raw(instance.clone(), handle, Box::new(())) };
        if !session.enumerate_swapchain_formats().map_err(at("list the picture formats"))?.contains(&FORMAT) {
            return Err("the runtime takes no RGBA pictures".into());
        }
        let space = |kind| session.create_reference_space(kind, xr::Posef::IDENTITY).map_err(at("make a space"));
        let made = Self {
            hmd: Panel::new(&session, hmd::SIZE).map_err(at("make the HMD panel"))?,
            wrist: Panel::new(&session, wrist::SIZE).map_err(at("make the wrist panel"))?,
            input: Input::new(&instance, &session).map_err(at("read the controllers"))?,
            view: space(xr::ReferenceSpaceType::VIEW)?,
            local: space(xr::ReferenceSpaceType::LOCAL)?,
            stream,
            waiter,
            session,
            instance,
            gpu,
            blend,
            running: false,
            has_content: false,
            wrist_on: None,
            drawn: None,
        };
        info!("OpenXR overlay on: {}", made.instance.properties().map(|p| p.runtime_name).unwrap_or_default());
        Ok(made)
    }

    /// One frame: reads the controllers, draws what changed and shows it. Whether anything shows.
    /// After an error the session is of no more use.
    fn frame(&mut self, settings: &Settings, mut set_afk: impl FnMut(bool)) -> Result<bool, String> {
        self.events(&mut set_afk)?;
        if !self.running {
            return Ok(false);
        }
        let now = Instant::now();
        if let Some(frame) = hmd::take_changes(now) {
            self.has_content = !frame.is_empty();
            if self.has_content {
                self.hmd.draw(&self.gpu, &hmd::frame_svg(&frame))?;
            }
        }
        if let Some(hand) = self.input.held(&self.session, settings).map_err(at("read the controllers"))? {
            self.wrist_on = Some((hand, now + WRIST_SHOWN_FOR));
        }
        let wrist_on = self.wrist_on.filter(|(_, until)| settings.wrist_overlay && now <= *until).map(|(hand, _)| hand);
        if wrist_on.is_some() {
            let (feed, changed) = wrist::feed();
            let live = wrist_live(&feed);
            if changed || self.drawn.as_ref() != Some(&live) {
                self.wrist.draw(&self.gpu, &wrist::svg(&feed, &live))?;
                self.drawn = Some(live);
            }
        }

        let state = self.waiter.wait().map_err(at("wait for a frame"))?;
        self.stream.begin().map_err(at("begin a frame"))?;
        let time = state.predicted_display_time;
        let mut quads = Vec::new();
        if state.should_render {
            if let Some(hand) = wrist_on
                && let Some(at_hand) = self.input.pose(hand, &self.local, time).map_err(at("find a controller"))?
            {
                let (pose, width) = quad(&wrist_transform(hand == 0));
                quads.push(self.wrist.layer(&self.local, (within(at_hand, pose), width)));
            }
            if self.has_content {
                quads.push(self.hmd.layer(&self.view, quad(&HMD_TRANSFORM)));
            }
        }
        let layers: Vec<&xr::CompositionLayerBase<'_, xr::Vulkan>> = quads.iter().map(|q| &**q).collect();
        self.stream.end(time, self.blend, &layers).map_err(at("show a frame"))?;
        Ok(self.has_content || wrist_on.is_some())
    }

    fn events(&mut self, set_afk: &mut impl FnMut(bool)) -> Result<(), String> {
        let mut buffer = xr::EventDataBuffer::new();
        while let Some(event) = self.instance.poll_event(&mut buffer).map_err(at("hear from the runtime"))? {
            match event {
                xr::Event::SessionStateChanged(change) => match change.state() {
                    xr::SessionState::READY => {
                        self.session
                            .begin(xr::ViewConfigurationType::PRIMARY_STEREO)
                            .map_err(at("begin the overlay session"))?;
                        self.running = true;
                    }
                    xr::SessionState::STOPPING => {
                        self.running = false;
                        self.session.end().map_err(at("end the overlay session"))?;
                    }
                    xr::SessionState::EXITING | xr::SessionState::LOSS_PENDING => {
                        return Err("the OpenXR runtime ended the overlay session".into());
                    }
                    _ => {}
                },
                xr::Event::InstanceLossPending(_) => return Err("the OpenXR runtime is going away".into()),
                xr::Event::UserPresenceChangedEXT(change) => set_afk(!change.is_user_present()),
                _ => {}
            }
        }
        Ok(())
    }
}

/// `xrCreateSession` with `XrSessionCreateInfoOverlayEXTX` in the chain, which the crate's own
/// `create_session` has no room for.
fn overlay_session(instance: &xr::Instance, system: xr::SystemId, gpu: &vulkan::Gpu) -> xr::Result<xr::sys::Session> {
    let overlay = xr::sys::SessionCreateInfoOverlayEXTX {
        ty: xr::sys::SessionCreateInfoOverlayEXTX::TYPE,
        next: std::ptr::null(),
        create_flags: xr::OverlaySessionCreateFlagsEXTX::EMPTY,
        session_layers_placement: PLACEMENT,
    };
    let binding = gpu.binding((&raw const overlay).cast());
    let info = xr::sys::SessionCreateInfo {
        ty: xr::sys::SessionCreateInfo::TYPE,
        next: (&raw const binding).cast(),
        create_flags: xr::SessionCreateFlags::EMPTY,
        system_id: system,
    };
    let mut session = xr::sys::Session::NULL;
    // SAFETY: the chain lives until the call returns, and its handles are the live device's.
    let result = unsafe { (instance.fp().create_session)(instance.as_raw(), &info, &mut session) };
    if result.into_raw() < 0 { Err(result) } else { Ok(session) }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A point of the panel through the OpenVR matrix and through the OpenXR pose.
    fn both_ways(m: &Matrix34, p: [f32; 3]) -> ([f32; 3], [f32; 3]) {
        let by_matrix = m.map(|row| row[0] * p[0] + row[1] * p[1] + row[2] * p[2] + row[3]);
        let (pose, width) = quad(m);
        let point = xr::Posef {
            orientation: xr::Quaternionf { x: 0.0, y: 0.0, z: 0.0, w: 1.0 },
            position: xr::Vector3f { x: p[0] * width, y: p[1] * width, z: p[2] * width },
        };
        let at = within(pose, point).position;
        (by_matrix, [at.x, at.y, at.z])
    }

    #[test]
    fn upstream_1545_the_panels_sit_where_the_steamvr_ones_do() {
        for m in [HMD_TRANSFORM, wrist_transform(true), wrist_transform(false)] {
            for p in [[0.0, 0.0, 0.0], [0.5, 0.0, 0.0], [0.0, 0.5, 0.0], [-0.5, 0.5, 0.25]] {
                let (matrix, pose) = both_ways(&m, p);
                for axis in 0..3 {
                    assert!((matrix[axis] - pose[axis]).abs() < 1e-5, "{m:?} {p:?}: {matrix:?} {pose:?}");
                }
            }
        }
        assert_eq!(quad(&HMD_TRANSFORM).1, 1.0);
        assert!((quad(&wrist_transform(true)).1 - 0.25).abs() < 1e-6);
    }

    #[test]
    fn upstream_1545_steamvr_goes_first_and_openxr_only_when_asked_for() {
        let named = |names: &[&str]| names.iter().map(|n| (1, (*n).to_owned())).collect::<Vec<_>>();
        assert!(wanted(true, &named(&["monado-service"])));
        assert!(!wanted(false, &named(&["monado-service"])), "off until asked for");
        assert!(!wanted(true, &named(&["monado-service", "vrserver"])));
    }

    #[test]
    fn upstream_1545_the_buttons_are_the_ones_steamvr_uses() {
        let of = |name: &str| BINDINGS.iter().find(|b| b.0.contains(name)).map(|b| (b.1, b.2)).unwrap();
        assert_eq!(of("touch"), (["y/click", "b/click"], ["x/click", "a/click"]), "B/Y and A/X, by hand");
        assert_eq!(of("vive"), (["menu/click"; 2], ["squeeze/click"; 2]));
    }

    #[test]
    fn upstream_1545_the_overlays_alpha_is_in_the_picture() {
        let mut rgba = [10, 20, 30, 255, 1, 2, 3, 0];
        fade(&mut rgba);
        assert_eq!(rgba, [10, 20, 30, 230, 1, 2, 3, 0]);
    }

    /// A packet for Monado's `remote` driver (`r_remote_data` in its `r_interface.h`): a head at
    /// eye height, and the hands in front of it, each held as one looks at a watch, with their B
    /// buttons up or down.
    fn remote_packet(b_held: [bool; 2]) -> Vec<u8> {
        fn pose(out: &mut Vec<u8>, turn: [f32; 4], position: [f32; 3]) {
            for v in turn.into_iter().chain(position) {
                out.extend(f32::to_le_bytes(v));
            }
        }
        let mut out = b"mndrmt3\0".to_vec();
        // Two views, each a field of view, a pose and padding, which are not marked valid.
        out.resize(8 + 2 * 48, 0);
        pose(&mut out, [0.0, 0.0, 0.0, 1.0], [0.0, 1.6, 0.0]);
        out.extend([0; 4]);
        // Pointing across the body with the back of the hand to the face.
        let half = std::f32::consts::FRAC_1_SQRT_2;
        for (hand, b_held) in b_held.into_iter().enumerate() {
            let side = if hand == 0 { -1.0 } else { 1.0 };
            let start = out.len();
            pose(&mut out, [half, 0.0, side * half, 0.0], [side * 0.2, 1.5, -0.5]);
            // Velocities, fingers and sticks at rest, then the flags: `active` is the second and
            // `b_click` the seventh.
            out.resize(start + 104, 0);
            let mut flags = [0; 16];
            flags[1] = 1;
            flags[6] = b_held.into();
            out.extend(flags);
        }
        out
    }

    // The whole path against a real runtime: Monado with its `remote` driver, which simulates a
    // headset and controllers, so no headset is needed. With
    // `{"active":"remote","remote":{"version":0,"port":4242}}` in
    // `~/.config/monado/config_v0.json` and `monado-service` running:
    // `cargo test -- --ignored a_running_monado`.
    #[test]
    #[ignore = "needs monado-service running with its remote driver"]
    fn a_running_monado_shows_the_overlays() {
        use std::io::Write;
        let mut remote = std::net::TcpStream::connect(("127.0.0.1", 4242)).expect("Monado's remote driver");
        remote.write_all(&remote_packet([false; 2])).unwrap();
        let mut session = Session::connect().unwrap();
        let settings = Settings { wrist_overlay: true, overlay_menu_button: true, ..Settings::default() };
        let run = |session: &mut Session, time: Duration| {
            let end = Instant::now() + time;
            let mut showing = false;
            while Instant::now() < end {
                showing = session.frame(&settings, |_| {}).unwrap();
                if !showing {
                    std::thread::sleep(Duration::from_millis(20));
                }
            }
            showing
        };
        assert!(!run(&mut session, Duration::from_secs(2)), "nothing to show yet");
        assert!(session.running);

        hmd::push("Ann".into(), "has joined".into(), Vec::new(), Duration::from_secs(4), hmd::Style::default());
        assert!(run(&mut session, Duration::from_secs(2)), "the toast shows");
        assert!(session.wrist_on.is_none());

        let row = crate::proto::WristRow {
            time: "12:00".into(),
            name: "Bee".into(),
            text: "is online".into(),
            ..Default::default()
        };
        wrist::set_feed(crate::proto::WristFeed { rows: vec![row; 12], background: true, ..Default::default() });
        for hand in [0, 1] {
            remote.write_all(&remote_packet([hand == 0, hand == 1])).unwrap();
            assert!(run(&mut session, Duration::from_secs(3)), "the button calls the wrist up");
            assert_eq!(session.wrist_on.map(|(on, _)| on), Some(hand));
        }
        assert!(session.drawn.is_some());
        assert!(!session.has_content, "the toast has gone");
        remote.write_all(&remote_packet([false; 2])).unwrap();
        assert!(run(&mut session, Duration::from_secs(5)), "it stays for a while after the button");
        assert!(!run(&mut session, WRIST_SHOWN_FOR), "and then goes");
        hmd::clear();
    }
}
