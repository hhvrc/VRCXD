//! The wrist overlay (the original vr.html's wrist half: Vr.vue's feed, device batteries and the
//! bottom bar), drawn as SVG and rasterised with resvg for `SetOverlayRaw`.

use std::sync::Mutex;

use crate::proto::{WristFeed, WristRow};

use super::icons::{FLAG_HEIGHT, FLAG_WIDTH, Icon, flag, status_dot};
use super::svg::{FONTS, ellipsis, escape, name_colour, text_width};
use super::{Device, DeviceKind};

/// `.wrist { width: 512px; height: 510px }`, drawn on a square texture.
pub const SIZE: u32 = 512;
const PANEL_HEIGHT: f32 = 510.0;
/// 18px at line-height 1.25.
const ROW_HEIGHT: f32 = 22.5;
const PAD_X: f32 = 10.0;
/// `.tracker-container { width: 48px }`.
const DEVICE_WIDTH: f32 = 48.0;
const DEVICE_HEIGHT: f32 = 40.0;
const STATUS_HEIGHT: f32 = 26.0;
/// Characters that fit on a row at 18px, for the original's ellipsis.
const ROW_CHARS: usize = 52;

/// `.x-friend-item .lucide` and `i.x-user-status`.
const ICON_SIZE: f32 = 20.0;
const DOT_SIZE: f32 = 13.0;

const BG: &str = "#18181b";
const BORDER: &str = "rgba(255,255,255,0.12)";
const TEXT_SECONDARY: &str = "#a1a1aa";
const TEXT_MUTED: &str = "#71717a";

struct State {
    feed: Option<WristFeed>,
    changed: bool,
    voice: Option<(std::time::Instant, String)>,
}

static FEED: Mutex<State> = Mutex::new(State { feed: None, changed: true, voice: None });

/// The server's wrist feed (the original's wristFeedUpdate): it decides the rows, with no page open.
pub fn set_feed(feed: WristFeed) {
    if let Ok(mut state) = FEED.lock() {
        state.feed = Some(feed);
        state.changed = true;
    }
}

/// A local acknowledgement lasts a few seconds, without replacing any server rows.
pub fn voice_feedback(text: &str) {
    if let Ok(mut state) = FEED.lock() {
        state.voice = Some((std::time::Instant::now(), text.into()));
        state.changed = true;
    }
}

/// The feed and whether it changed since the last call.
pub fn feed() -> (WristFeed, bool) {
    match FEED.lock() {
        Ok(mut state) => {
            let mut feed = state.feed.clone().unwrap_or_default();
            if let Some((when, text)) = &state.voice {
                if when.elapsed() < std::time::Duration::from_secs(4) {
                    feed.rows.insert(0, WristRow { name: "Voice".into(), text: text.clone(), ..Default::default() });
                } else {
                    state.voice = None;
                    state.changed = true;
                }
            }
            (feed, std::mem::take(&mut state.changed))
        }
        Err(_) => (WristFeed::default(), false),
    }
}

/// The device row as the original's updateStatsLoop orders it: headset, left and right
/// controllers, other controllers, then trackers, the connected ones first, and every connected
/// base station folded into one entry whose number is how many there are.
pub fn device_row(devices: &[Device]) -> Vec<Device> {
    let rank = |d: &Device| match d.kind {
        DeviceKind::Headset => 0,
        DeviceKind::LeftController => 1,
        DeviceKind::RightController => 2,
        DeviceKind::Controller => 3,
        DeviceKind::Tracker | DeviceKind::Base => 4,
    };
    let base = |d: &&Device| d.kind == DeviceKind::Base && d.connected;
    let mut row: Vec<Device> = devices.iter().filter(|d| !base(d)).cloned().collect();
    row.sort_by_key(|d| (!d.connected, rank(d)));
    let bases = devices.iter().filter(base).count();
    if bases > 0 {
        row.push(Device {
            kind: DeviceKind::Base,
            connected: true,
            charging: false,
            battery: bases as f32,
            tracking: "Running_OK",
        });
    }
    row
}

/// The original's formatSeconds: mm:ss, with hh: in front past an hour.
pub fn format_seconds(seconds: f64) -> String {
    let t = seconds.max(0.0).floor() as u64;
    let (h, m, s) = (t / 3600, t / 60 % 60, t % 60);
    if h > 0 { format!("{h:02}:{m:02}:{s:02}") } else { format!("{m:02}:{s:02}") }
}

/// What changes on the wrist from second to second, beside the feed.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct Live {
    /// The clock, as the original's currentTime.
    pub clock: String,
    pub now_ms: i64,
    /// The CPU load when vrOverlayCpuUsage is on.
    pub cpu: Option<u32>,
    /// The PC's uptime when pcUptimeOnFeed is on.
    pub pc_uptime_ms: Option<i64>,
    /// What plays: the name, seconds played and the length.
    pub playing: Option<(String, u64, u64)>,
    pub devices: Vec<Device>,
}

/// The icon Vr.vue picks for a device row.
pub fn icon(device: &Device) -> &'static [u8] {
    macro_rules! png {
        ($($part:literal),+) => {
            include_bytes!(concat!(env!("CARGO_MANIFEST_DIR"), "/assets/vr/", $($part),+, ".png")).as_slice()
        };
    }
    macro_rules! states {
        ($prefix:literal) => {
            if !device.connected {
                png!($prefix, "_status_off")
            } else if device.charging {
                png!($prefix, "_status_ready_charging")
            } else if device.battery < 20.0 {
                png!($prefix, "_status_ready_low")
            } else {
                png!($prefix, "_status_ready")
            }
        };
    }
    match device.kind {
        DeviceKind::Headset => states!("headset_quest"),
        DeviceKind::LeftController => states!("left_controller"),
        DeviceKind::RightController => states!("right_controller"),
        DeviceKind::Controller => states!("controller"),
        DeviceKind::Tracker => states!("tracker"),
        DeviceKind::Base if device.connected => png!("base_status_ready"),
        DeviceKind::Base => png!("base_status_off"),
    }
}

/// The battery caption: a percentage, or a base station's "Nx" when it is not 100.
fn caption(device: &Device) -> String {
    let battery = device.battery.round() as i64;
    match device.kind {
        DeviceKind::Base if battery == 100 => String::new(),
        DeviceKind::Base => format!("{battery}x"),
        _ => format!("{battery}%"),
    }
}

/// The bottom bar's timers: in this instance, online for, the PC's uptime, joined by " | ".
fn timers(feed: &WristFeed, live: &Live) -> String {
    // Unix milliseconds, 0 for none; a time past i64 is not a real one and reads as just now.
    let since =
        |at: u64| (at > 0).then(|| super::system::time_to_text(live.now_ms - i64::try_from(at).unwrap_or(live.now_ms)));
    let parts: Vec<String> = [
        since(feed.location_since_ms),
        since(feed.online_since_ms),
        live.pc_uptime_ms.map(super::system::time_to_text),
    ]
    .into_iter()
    .flatten()
    .collect();
    if parts.is_empty() {
        return String::new();
    }
    let label = if feed.minimal { String::new() } else { format!("{} ", feed.timer_label) };
    format!("{label}{}", parts.join(" | "))
}

/// A piece of a feed row that is not one sentence, in the order Vr.vue puts them.
#[derive(Debug, Clone, PartialEq)]
enum Part<'a> {
    Icon(Icon),
    /// A VRChat status, as its coloured dot.
    Dot(&'a str),
    /// An instance's region, as its flag.
    Flag(&'a str),
    Name(&'a str),
    Text(&'a str),
}

/// The text with the place it names as VrLocation.vue draws one: the region's flag before it and,
/// for a strict instance, a lock after it.
fn placed<'a>(row: &'a WristRow, text: &'a str) -> Vec<Part<'a>> {
    let place = row.location.trim();
    let (before, place, after) = match text.find(place) {
        Some(at) if !place.is_empty() => (&text[..at], place, &text[at + place.len()..]),
        _ => ("", text, ""),
    };
    let mut out = vec![Part::Text(before)];
    if !row.region.is_empty() {
        out.push(Part::Flag(&row.region));
    }
    out.push(Part::Text(place));
    if row.strict {
        out.push(Part::Icon(Icon::Lock));
    }
    out.push(Part::Text(after));
    out
}

/// Whether the avatar changed into is public or private, as the dot Vr.vue puts before its name.
fn release_dot(row: &WristRow) -> Option<Part<'static>> {
    match row.release_status.as_str() {
        "public" => Some(Part::Dot("active")),
        "private" => Some(Part::Dot("ask me")),
        _ => None,
    }
}

/// What Vr.vue draws for a row instead of a sentence. None for a row drawn as its name and text.
fn parts(row: &WristRow, minimal: bool) -> Option<Vec<Part<'_>>> {
    let marked = !row.region.is_empty() || row.strict;
    match kind_parts(row, minimal) {
        Some(parts) if marked => Some(
            parts
                .into_iter()
                .flat_map(|part| match part {
                    Part::Text(text) => placed(row, text),
                    other => vec![other],
                })
                .collect(),
        ),
        None if marked => {
            let mut parts = vec![Part::Name(&row.name)];
            parts.extend(placed(row, &row.text));
            Some(parts)
        }
        parts => parts,
    }
}

/// The parts of a row's kind, before its place is marked: the status dots, an avatar's release dot
/// and the group event icons in both feeds, and the icons in the minimal one. None for every other
/// row, and also for one whose kind an older server left out or a newer one added.
fn kind_parts(row: &WristRow, minimal: bool) -> Option<Vec<Part<'_>>> {
    use Part::{Dot, Name, Text};
    let icon = Part::Icon;
    let (name, text) = (Name(&row.short_name), Text(&row.short_text));
    if row.kind == "Status" && !row.status.is_empty() {
        return Some(if row.previous_status.is_empty() {
            vec![name, Dot(&row.status), text]
        } else {
            vec![name, Dot(&row.previous_status), icon(Icon::ArrowRight), Dot(&row.status)]
        });
    }
    if !minimal {
        return match row.kind.as_str() {
            "AvatarChange" => {
                let before = row.text.strip_suffix(row.short_text.as_str())?;
                Some(vec![Name(&row.name), Text(before), release_dot(row)?, text])
            }
            // The full feed's only rows with a group icon, where it says the message alone.
            "group.event.created" if !row.short_name.is_empty() => Some(vec![icon(Icon::CalendarPlus), name]),
            "group.event.starting" if !row.short_name.is_empty() => Some(vec![icon(Icon::Clock), name]),
            _ => None,
        };
    }
    let after = |shown: Icon| Some(vec![icon(shown), Name(&row.short_name), Text(&row.short_text)]);
    let pair = |shown: Icon, mark: Icon| Some(vec![icon(shown), icon(mark), Name(&row.short_name)]);
    match row.kind.as_str() {
        "GPS" if row.traveling => Some(vec![name, icon(Icon::Loader), text]),
        "GPS" => Some(vec![name, text]),
        "Location" => Some(vec![text]),
        "Offline" => Some(vec![name, icon(Icon::X)]),
        "Online" => Some(vec![name, icon(Icon::Check), text]),
        "OnPlayerJoining" => pair(Icon::Play, Icon::Loader),
        "OnPlayerJoined" => after(Icon::Play),
        "OnPlayerLeft" => after(Icon::PlayBack),
        "BlockedOnPlayerJoined" => pair(Icon::Play, Icon::Ban),
        "BlockedOnPlayerLeft" => pair(Icon::PlayBack, Icon::Ban),
        "MutedOnPlayerJoined" => pair(Icon::Play, Icon::VolumeX),
        "MutedOnPlayerLeft" => pair(Icon::PlayBack, Icon::VolumeX),
        "Blocked" => after(Icon::Ban),
        "Unblocked" => after(Icon::Circle),
        "Muted" => after(Icon::VolumeX),
        "Unmuted" => after(Icon::Volume),
        "VideoPlay" => after(Icon::TvMinimalPlay),
        "invite" | "requestInvite" | "inviteResponse" | "requestInviteResponse" | "group.queueReady" => {
            after(Icon::Send)
        }
        "friendRequest" => after(Icon::HeartPlus),
        "Friend" => after(Icon::Heart),
        "Unfriend" => after(Icon::ThumbsDown),
        // The new name is a name as well, so it is drawn as one.
        "DisplayName" => Some(vec![icon(Icon::Pencil), name, icon(Icon::ArrowRight), Name(&row.short_text)]),
        // The old level is empty when the server has none on record.
        "TrustLevel" => {
            let before = Text(&row.previous_trust_level);
            Some(vec![icon(Icon::GraduationCap), name, before, icon(Icon::ArrowRight), text])
        }
        "Bio" => after(Icon::NotebookPen),
        "boop" => after(Icon::HeartHandshake),
        "groupChange" | "group.invite" | "group.joinRequest" | "group.transfer" => after(Icon::Tag),
        "group.announcement" | "group.informative" => after(Icon::Megaphone),
        "group.event.created" => after(Icon::CalendarPlus),
        "group.event.starting" => after(Icon::CalendarCheck),
        "instance.closed" => after(Icon::CircleX),
        "PortalSpawn" => after(Icon::Music),
        "AvatarChange" => Some(
            [Some(icon(Icon::Footprints)), Some(name), release_dot(row), Some(text)].into_iter().flatten().collect(),
        ),
        "ChatBoxMessage" => after(Icon::MessageSquare),
        "Event" => after(Icon::TriangleAlert),
        // Both the sender and the message are names in the original.
        "External" => Some(vec![icon(Icon::Info), name, Name(&row.short_text)]),
        _ => None,
    }
}

/// The text cut with an ellipsis to fit `room` pixels at 18px, and how wide that is.
fn fit(text: &str, weight: u32, room: f32) -> (String, f32) {
    // More never fits, and measuring a whole chat message would be work for nothing.
    let mut keep = text.chars().count().min(2 * ROW_CHARS);
    loop {
        let cut = ellipsis(text, keep);
        let width = text_width(&cut, 18.0, weight);
        if width <= room || keep <= 1 {
            return (cut, width);
        }
        keep = ((keep as f32 * room / width) as usize).clamp(1, keep - 1);
    }
}

/// A row of parts, each placed after the one before it with the gaps of vr.css.
fn parts_svg(row: &WristRow, parts: &[Part<'_>], top: f32, baseline: f32) -> String {
    let mut out = format!(
        r#"<text x="{PAD_X}" y="{baseline}" font-size="14" font-weight="600" fill="{TEXT_MUTED}">{}</text>"#,
        escape(&row.time)
    );
    let right = SIZE as f32 - PAD_X;
    let mut x = PAD_X + text_width(&row.time, 14.0, 600) + 6.0;
    for (i, part) in parts.iter().enumerate() {
        let (text, weight, colour) = match *part {
            Part::Icon(_) if x + ICON_SIZE > right => break,
            Part::Icon(icon) => {
                out += &icon.svg(x, top + (ROW_HEIGHT - ICON_SIZE) / 2.0, ICON_SIZE, TEXT_SECONDARY);
                x += ICON_SIZE + 6.0;
                continue;
            }
            Part::Dot(_) if x + DOT_SIZE > right => break,
            Part::Dot(status) => {
                out += &status_dot(status, x, top + (ROW_HEIGHT - DOT_SIZE) / 2.0, DOT_SIZE);
                x += DOT_SIZE + 3.0;
                continue;
            }
            Part::Flag(_) if x + FLAG_WIDTH > right => break,
            Part::Flag(region) => {
                out += &flag(region, x, top + (ROW_HEIGHT - FLAG_HEIGHT) / 2.0);
                x += FLAG_WIDTH + 5.0;
                continue;
            }
            Part::Name(name) => (name.trim(), 600, name_colour(&row.colour, row.favorite, row.friend)),
            Part::Text(text) => (text.trim(), 400, TEXT_SECONDARY),
        };
        if text.is_empty() {
            continue;
        }
        // A long world name leaves the lock after it its place.
        let lock = if parts.get(i + 1) == Some(&Part::Icon(Icon::Lock)) { ICON_SIZE + 5.0 } else { 0.0 };
        let (text, width) = fit(text, weight, right - x - lock);
        if x + width > right {
            break;
        }
        out += &format!(
            r#"<text x="{x}" y="{baseline}" font-size="18" font-weight="{weight}" fill="{colour}">{}</text>"#,
            escape(&text)
        );
        x += width + 5.0;
    }
    out
}

/// The wrist panel: the feed rows, the device row, what plays and the two-row bottom bar.
pub fn svg(feed: &WristFeed, live: &Live) -> String {
    let mut out = format!(
        r#"<svg xmlns="http://www.w3.org/2000/svg" width="{SIZE}" height="{SIZE}" viewBox="0 0 {SIZE} {SIZE}"><g font-family="{FONTS}">"#
    );
    if feed.background {
        out += &format!(
            r#"<rect x="0.5" y="0.5" width="511" height="{}" rx="8" fill="{BG}" stroke="{BORDER}"/>"#,
            PANEL_HEIGHT - 1.0
        );
    }
    let devices = if feed.hide_devices { Vec::new() } else { device_row(&live.devices) };
    let status_top = PANEL_HEIGHT - 2.0 * STATUS_HEIGHT;
    let playing_top = status_top - if live.playing.is_some() { STATUS_HEIGHT } else { 0.0 };
    let bottom = playing_top - if devices.is_empty() { 0.0 } else { DEVICE_HEIGHT };
    // .x-container { padding: 6px 10px 2px }
    let fit = ((bottom - 8.0) / ROW_HEIGHT).floor().max(0.0) as usize;
    for (i, row) in feed.rows.iter().take(fit).enumerate() {
        let baseline = 6.0 + (i as f32 + 1.0) * ROW_HEIGHT - 5.0;
        if i % 2 == 1 {
            out += &format!(
                r#"<rect x="1" y="{}" width="510" height="{ROW_HEIGHT}" fill="rgba(255,255,255,0.015)"/>"#,
                6.0 + i as f32 * ROW_HEIGHT
            );
        }
        if let Some(parts) = parts(row, feed.minimal) {
            out += &parts_svg(row, &parts, 6.0 + i as f32 * ROW_HEIGHT, baseline);
            continue;
        }
        let name_color = name_colour(&row.colour, row.favorite, row.friend);
        let name = ellipsis(&row.name, ROW_CHARS);
        let text = ellipsis(&row.text, ROW_CHARS.saturating_sub(row.time.chars().count() + name.chars().count() + 2));
        out += &format!(
            r#"<text x="{PAD_X}" y="{baseline}" font-size="18" fill="{TEXT_SECONDARY}"><tspan font-size="14" font-weight="600" fill="{TEXT_MUTED}">{}</tspan> <tspan font-weight="600" fill="{name_color}">{}</tspan> {}</text>"#,
            escape(&row.time),
            escape(&name),
            escape(&text)
        );
    }
    if !devices.is_empty() {
        let width = ((SIZE as f32 - 2.0 * PAD_X) / devices.len() as f32).max(DEVICE_WIDTH);
        for (i, device) in devices.iter().enumerate() {
            let cx = PAD_X + width * (i as f32 + 0.5);
            let y = bottom + 3.0;
            let opacity = if device.tracking == "Running_OK" || device.kind == DeviceKind::Base { 0.9 } else { 0.5 };
            out += &format!(
                r#"<image x="{}" y="{y}" height="20" width="20" opacity="{opacity}" href="data:image/png;base64,{}"/>"#,
                cx - 10.0,
                crate::actions::notify::base64(icon(device))
            );
            out += &format!(
                r#"<text x="{cx}" y="{}" font-size="14" font-weight="500" text-anchor="middle" fill="{TEXT_SECONDARY}">{}</text>"#,
                y + 35.0,
                caption(device)
            );
        }
    }
    let right = SIZE as f32 - PAD_X;
    let line = |y: f32, left: &str, right_text: &str| {
        format!(
            r#"<text x="{PAD_X}" y="{y}" font-size="18" fill="{TEXT_SECONDARY}">{}</text><text x="{right}" y="{y}" font-size="18" text-anchor="end" fill="{TEXT_SECONDARY}">{}</text>"#,
            escape(left),
            escape(right_text)
        )
    };
    if let Some((name, played, length)) = &live.playing {
        // The name, the time left and a 3px bar of how much has played.
        let y = playing_top + 19.0;
        out += &format!(
            r##"<text x="{PAD_X}" y="{y}" font-size="18" font-weight="500" fill="#e4e4e7">{}</text><text x="{right}" y="{y}" font-size="18" text-anchor="end" fill="{TEXT_SECONDARY}">{}</text>"##,
            escape(&ellipsis(name, 40)),
            format_seconds(length.saturating_sub(*played) as f64)
        );
        let share = if *length > 0 { (*played as f32 / *length as f32).min(1.0) } else { 0.0 };
        out += &format!(
            r##"<rect x="{}" y="{}" width="{}" height="3" fill="#e4e4e7"/>"##,
            PAD_X + 5.0,
            playing_top + 23.0,
            (SIZE as f32 - 2.0 * PAD_X - 5.0) * share
        );
    }
    let labelled = |label: &str| if feed.minimal || label.is_empty() { String::new() } else { format!("{label} ") };
    let players = if feed.status.is_empty() {
        String::new()
    } else {
        format!("{}{}", labelled(&feed.players_label), feed.status)
    };
    out += &line(status_top + 19.0, &players, &timers(feed, live));
    let cpu = live.cpu.map(|c| format!("{} {c}% ", feed.cpu_label)).unwrap_or_default();
    let online = format!("{cpu}{} {}", feed.online_label, feed.online_friends);
    out += &line(PANEL_HEIGHT - 8.0, online.trim(), &live.clock);
    out += "</g></svg>";
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    use DeviceKind::*;

    fn device(kind: DeviceKind, connected: bool, charging: bool, battery: f32) -> Device {
        Device { kind, connected, charging, battery, tracking: "Running_OK" }
    }

    #[test]
    fn upstream_51_each_device_gets_the_original_icon_and_caption() {
        let png = |d: &Device| icon(d).len();
        let off = device(LeftController, false, false, 80.0);
        let low = device(LeftController, true, false, 10.0);
        let ok = device(LeftController, true, false, 80.0);
        // The hand must be recognisable even when both controllers have the same charge.
        assert_ne!(icon(&ok), icon(&device(RightController, true, false, 80.0)));
        assert_ne!(png(&off), png(&low));
        assert_ne!(png(&low), png(&ok));
        assert_eq!(caption(&ok), "80%");
        assert_eq!(caption(&device(Base, true, false, 100.0)), "");
        assert_eq!(caption(&device(Base, true, false, 3.0)), "3x");
    }

    #[test]
    fn upstream_20_the_device_row_is_ordered_and_base_stations_fold_into_a_count() {
        let row = device_row(&[
            device(Tracker, true, false, 90.0),
            device(Base, true, false, 100.0),
            device(RightController, false, false, 50.0),
            device(Base, true, false, 100.0),
            device(Headset, true, false, 70.0),
            device(LeftController, true, false, 60.0),
            device(Base, false, false, 100.0),
        ]);
        let kinds: Vec<_> = row.iter().map(|d| (d.kind, d.connected, d.battery as i32)).collect();
        assert_eq!(
            kinds,
            [
                (Headset, true, 70),
                (LeftController, true, 60),
                (Tracker, true, 90),
                (RightController, false, 50),
                (Base, false, 100),
                (Base, true, 2)
            ]
        );
        assert_eq!(format_seconds(65.9), "01:05");
        assert_eq!(format_seconds(3725.0), "01:02:05");
    }

    // An invite response on the wrist ran the name and the message together.
    #[test]
    fn upstream_1434_a_responses_name_and_message_have_a_space_between_them() {
        let text = "has responded to your invite on my way";
        let feed = WristFeed {
            rows: vec![WristRow { time: "12:00".into(), name: "Bee".into(), text: text.into(), ..WristRow::default() }],
            ..WristFeed::default()
        };
        let spaced = svg(&feed, &Live::default());
        assert!(spaced.contains(&format!("Bee</tspan> {text}")), "{spaced}");
        // The space is drawn, not swallowed between the two runs of text. On Windows only, where the
        // overlay's first font is sure to be there to draw with.
        if cfg!(windows) {
            let joined = spaced.replace(&format!("</tspan> {text}"), &format!("</tspan>{text}"));
            let draw = |svg: &str| crate::vr::svg::render(svg, SIZE, SIZE).expect("renders");
            assert!(draw(&spaced) != draw(&joined));
        }
    }

    fn row(kind: &str) -> WristRow {
        WristRow {
            time: "12:00".into(),
            name: "Bee".into(),
            text: "the whole sentence".into(),
            kind: kind.into(),
            short_name: "Bee".into(),
            short_text: "short".into(),
            ..WristRow::default()
        }
    }

    fn draw(row: WristRow, minimal: bool) -> String {
        svg(&WristFeed { rows: vec![row], minimal, ..WristFeed::default() }, &Live::default())
    }

    #[test]
    fn a_status_row_shows_dots_in_both_feeds() {
        use Part::*;
        let described = WristRow { status: "join me".into(), ..row("Status") };
        let switched = WristRow { previous_status: "busy".into(), short_text: String::new(), ..described.clone() };
        for minimal in [false, true] {
            assert_eq!(parts(&described, minimal), Some(vec![Name("Bee"), Dot("join me"), Text("short")]));
            assert_eq!(
                parts(&switched, minimal),
                Some(vec![Name("Bee"), Dot("busy"), Icon(super::Icon::ArrowRight), Dot("join me")])
            );
            let svg = draw(switched.clone(), minimal);
            let (busy, join_me) = (svg.find("#ff2c2c").expect("busy"), svg.find("#00b8ff").expect("join me"));
            assert!(busy < join_me && !svg.contains("the whole sentence"), "{svg}");
        }
        // Without the status there is no dot to draw, so the sentence says it.
        assert!(draw(row("Status"), false).contains("the whole sentence"));
    }

    #[test]
    fn upstream_96_the_minimal_feed_draws_icons_and_the_full_one_sentences() {
        use Part::*;
        assert!(draw(row("OnPlayerLeft"), false).contains("Bee</tspan> the whole sentence"));
        let left = draw(row("OnPlayerLeft"), true);
        assert!(left.contains("rotate(180 12 12)") && !left.contains("the whole sentence"), "{left}");
        let way = WristRow { traveling: true, ..row("GPS") };
        assert_eq!(parts(&way, true), Some(vec![Name("Bee"), Icon(super::Icon::Loader), Text("short")]));
        assert_eq!(parts(&row("GPS"), true), Some(vec![Name("Bee"), Text("short")]));
        assert_eq!(
            parts(&row("DisplayName"), true),
            Some(vec![Icon(super::Icon::Pencil), Name("Bee"), Icon(super::Icon::ArrowRight), Name("short")])
        );
        // An older server sends no kind and a newer one may send others: both read as sentences.
        assert!(draw(row(""), true).contains("the whole sentence"));
        assert!(draw(row("SomethingNew"), true).contains("the whole sentence"));
    }

    #[test]
    fn a_place_has_its_regions_flag_before_it_and_a_lock_after_a_strict_one() {
        use Part::*;
        let place = "Club friends+";
        let gps = WristRow {
            text: format!("is in {place}"),
            short_text: place.into(),
            location: place.into(),
            region: "eu".into(),
            strict: true,
            ..row("GPS")
        };
        let lock = Icon(super::Icon::Lock);
        assert_eq!(
            parts(&gps, false),
            Some(vec![Name("Bee"), Text("is in "), Flag("eu"), Text(place), lock.clone(), Text("")])
        );
        assert_eq!(parts(&gps, true), Some(vec![Name("Bee"), Text(""), Flag("eu"), Text(place), lock, Text("")]));
        for minimal in [false, true] {
            let svg = draw(gps.clone(), minimal);
            let at = |what: &str| svg.find(what).unwrap_or_else(|| panic!("{what} in {svg}"));
            assert!(at("<image") < at(place) && at(place) < at("M7 11V7"));
            // However long the world's name, the lock is still on the row.
            let long = "W".repeat(5000);
            let wide = WristRow { text: long.clone(), short_text: long.clone(), location: long, ..gps.clone() };
            assert!(draw(wide, minimal).contains("M7 11V7"));
        }
        // What was written with an invite comes after the place, and an instance that is not strict has no lock.
        let invite = WristRow {
            text: format!("has invited you to {place} , hi"),
            strict: false,
            kind: "invite".into(),
            ..gps.clone()
        };
        assert_eq!(
            parts(&invite, false),
            Some(vec![Name("Bee"), Text("has invited you to "), Flag("eu"), Text(place), Text(" , hi")])
        );
        // An older server marks nothing, so the row stays a sentence.
        let older = WristRow { region: String::new(), strict: false, location: String::new(), ..gps };
        assert!(draw(older, false).contains("Bee</tspan> is in Club friends+"));
    }

    #[test]
    fn an_avatar_change_shows_whether_the_avatar_is_public() {
        use Part::*;
        let change = |release: &str| WristRow {
            text: "changed into avatar Fox".into(),
            short_text: "Fox".into(),
            release_status: release.into(),
            ..row("AvatarChange")
        };
        for (release, dot) in [("public", "active"), ("private", "ask me")] {
            assert_eq!(
                parts(&change(release), false),
                Some(vec![Name("Bee"), Text("changed into avatar "), Dot(dot), Text("Fox")])
            );
            assert_eq!(
                parts(&change(release), true),
                Some(vec![Icon(super::Icon::Footprints), Name("Bee"), Dot(dot), Text("Fox")])
            );
        }
        // The game log does not say, and a guess would be wrong half the time.
        assert_eq!(parts(&change(""), false), None);
        assert_eq!(parts(&change(""), true), Some(vec![Icon(super::Icon::Footprints), Name("Bee"), Text("Fox")]));
    }

    #[test]
    fn the_old_trust_level_is_before_the_arrow() {
        let trust =
            WristRow { previous_trust_level: "New User".into(), short_text: "User".into(), ..row("TrustLevel") };
        let svg = draw(trust.clone(), true);
        let at = |what: &str| svg.find(what).unwrap_or_else(|| panic!("{what} in {svg}"));
        assert!(at(">New User<") < at("m12 5 7 7-7 7") && at("m12 5 7 7-7 7") < at(">User<"));
        assert!(!draw(WristRow { previous_trust_level: String::new(), ..trust }, true).contains("New User"));
    }

    #[test]
    fn group_events_have_their_icon_in_the_full_feed_too() {
        use Part::*;
        let event =
            |kind: &str| WristRow { short_name: "Party at nine".into(), short_text: String::new(), ..row(kind) };
        let created = event("group.event.created");
        assert_eq!(parts(&created, false), Some(vec![Icon(super::Icon::CalendarPlus), Name("Party at nine")]));
        assert_eq!(
            parts(&event("group.event.starting"), false),
            Some(vec![Icon(super::Icon::Clock), Name("Party at nine")])
        );
        assert_eq!(parts(&event("group.announcement"), false), None, "the original gives these no icon");
        assert_eq!(parts(&WristRow { short_name: String::new(), ..created }, false), None);
    }

    // The server's table of kinds, so a kind added there gets an icon here.
    #[test]
    fn every_kind_of_the_servers_has_a_minimal_row() {
        let table: serde_json::Value =
            serde_json::from_str(include_str!("../../../server/Common/Protos/notification-kinds.json")).unwrap();
        let kinds = table["kinds"].as_array().expect("the kinds");
        assert!(!kinds.is_empty());
        for kind in kinds {
            let key = kind["key"].as_str().expect("a key");
            let row = WristRow { status: "active".into(), ..row(key) };
            assert!(parts(&row, true).is_some(), "{key} has no icon");
        }
    }

    #[test]
    fn a_row_of_parts_is_escaped_and_stays_on_the_panel() {
        let long = WristRow {
            short_name: "<Bee>".into(),
            short_text: "W".repeat(5000),
            colour: "#ff00aa".into(),
            ..row("ChatBoxMessage")
        };
        let svg = draw(long.clone(), true);
        assert!(svg.contains("&lt;Bee&gt;") && svg.contains("#ff00aa") && svg.contains("W…"), "{svg}");
        let pixels = crate::vr::svg::render(&svg, SIZE, SIZE).expect("renders");
        let edge = SIZE - PAD_X as u32 + 1;
        let over = (0..30).any(|y| (edge..SIZE).any(|x| pixels[((y * SIZE + x) * 4 + 3) as usize] > 0));
        assert!(!over, "nothing in the right padding");
        // A name that takes the whole row leaves out what comes after it.
        let name = WristRow { short_name: "W".repeat(5000), status: "busy".into(), ..row("Status") };
        assert!(!draw(name, true).contains("#ff2c2c"));
    }

    #[test]
    fn the_wrist_panel_shows_the_feed_devices_and_clock() {
        let feed = WristFeed {
            rows: (0..40)
                .map(|i| WristRow {
                    time: "12:00".into(),
                    name: format!("<Friend{i}>"),
                    text: "has logged in".into(),
                    friend: true,
                    favorite: i == 0,
                    colour: if i == 1 { "#ff00aa".into() } else { String::new() },
                    ..WristRow::default()
                })
                .collect(),
            background: true,
            status: "3 (1)".into(),
            location_since_ms: 10_000_000 - 725_000,
            online_since_ms: 10_000_000 - 3_725_000,
            online_friends: 7,
            timer_label: "Timer:".into(),
            players_label: "Players:".into(),
            cpu_label: "CPU:".into(),
            online_label: "Online:".into(),
            ..WristFeed::default()
        };
        let live = Live {
            clock: "11/11/2026 13:37:00".into(),
            now_ms: 10_000_000,
            cpu: Some(12),
            pc_uptime_ms: Some(90_061_000),
            playing: Some(("Song".into(), 30, 200)),
            devices: vec![device(Headset, true, true, 55.0)],
        };
        let svg = svg(&feed, &live);
        assert!(svg.contains("&lt;Friend0&gt;"));
        assert!(svg.contains("#fbbf24"), "the favorite");
        assert!(svg.contains("#ff00aa"), "the tag colour");
        assert!(!svg.contains("Friend30"), "only the rows that fit");
        assert!(svg.contains("55%") && svg.contains("13:37:00") && svg.contains("Players: 3 (1)"));
        assert!(svg.contains("Timer: 12m | 1h 2m | 1d 1h 1m"));
        assert!(svg.contains("CPU: 12% Online: 7"));
        assert!(svg.contains("Song") && svg.contains("02:50"));
        let minimal = super::svg(&WristFeed { minimal: true, ..feed.clone() }, &live);
        assert!(minimal.contains(">3 (1)<") && minimal.contains(">12m | 1h 2m | 1d 1h 1m<"));
        let pixels = crate::vr::svg::render(&svg, SIZE, SIZE).expect("renders");
        assert_eq!(pixels[3], 0, "the rounded corner is clear");
        assert_eq!(pixels[((256 * SIZE + 256) * 4 + 3) as usize], 255, "the panel is opaque");
    }
}
