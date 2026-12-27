//! Reads and sets the parameters of the avatar VRChat wears, for avatar presets. The original has
//! no counterpart.
//!
//! VRChat takes parameter changes over OSC (UDP, unanswered) and shows its current avatar and
//! parameters over OSCQuery, an HTTP server on a random loopback port. That port is announced over
//! mDNS, where any program can announce anything and nothing says which client an answer is from. So
//! it is found through the system's socket table instead: the ports the one running VRChat process
//! listens on, asked for their `HOST_INFO`. That also names the OSC port, so `--osc=` launch options
//! need no setting here. Nothing outside this PC's loopback is ever contacted.
//!
//! With several VRChat clients running, everything is refused: OSC does not say which account a port
//! belongs to, and by default they all ask for the same one.

mod catalogue;
mod controls;
mod listeners;
pub(super) use catalogue::{ControlInfo, catalogue};
pub(super) use controls::{Control, label, live_avatar, send_control, slider_value, toggle_choices, toggle_value};

use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::net::{Ipv4Addr, SocketAddr};
use std::sync::Mutex;
use std::time::Duration;

use futures_util::StreamExt;
use futures_util::stream::FuturesUnordered;
use serde_json::Value;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpStream, UdpSocket};
use tokio::time::Instant;

const REQUEST_TIMEOUT: Duration = Duration::from_secs(2);
/// An avatar's whole tree is far below this, even with thousands of parameters.
const MAX_ANSWER: usize = 4 * 1024 * 1024;
/// Between the two looks that must agree before an avatar counts as loaded.
const SETTLE: Duration = Duration::from_millis(200);
/// How long VRChat gets to show the values it was sent.
const CONFIRM: Duration = Duration::from_secs(2);
const CONFIRM_EVERY: Duration = Duration::from_millis(100);
/// Between switching off and switching on, so that the avatar's own parameter drivers have run on
/// the first before the second arrives. Messages of one frame would reach them together.
const OFF_FIRST: Duration = Duration::from_millis(100);
/// How much longer other ports get to say they are VRChat too, once one of them has.
const RIVAL: Duration = Duration::from_millis(100);
const MAX_PARAMETERS: usize = 1024;
const MAX_NAME: usize = 256;
/// How far a float may read back from what was sent; a synced one has steps of 1/127.
const FLOAT_TOLERANCE: f64 = 0.01;

/// VRChat's built-in parameters (its docs, "Animator Parameters") and the emote the default menu
/// plays: the game, tracking or the moment sets them, so they are no part of how an avatar is set up.
const BUILT_IN: &[&str] = &[
    "AFK",
    "AngularY",
    "AvatarVersion",
    "Earmuffs",
    "EyeHeightAsMeters",
    "EyeHeightAsPercent",
    "EyeTrackingActive",
    "ExpressionTrackingActive",
    "GestureLeft",
    "GestureLeftWeight",
    "GestureRight",
    "GestureRightWeight",
    "Grounded",
    "InStation",
    "IsAnimatorEnabled",
    "IsLocal",
    "IsOnFriendsList",
    "LipTrackingActive",
    "MuteSelf",
    "PreviewMode",
    "ScaleFactor",
    "ScaleFactorInverse",
    "ScaleModified",
    "Seated",
    "TrackingType",
    "Upright",
    "VRCEmote",
    "VRMode",
    "VelocityMagnitude",
    "VelocityX",
    "VelocityY",
    "VelocityZ",
    "Viseme",
    "Voice",
];

/// What a PhysBone appends to its parameter's name.
const PHYS_BONE: &[&str] = &["_IsGrabbed", "_IsPosed", "_Angle", "_Stretch", "_Squish"];

/// The client found last, with its process. It is asked again before it is used, which spares the
/// wait for the ports of the game that never answer.
static KNOWN: Mutex<Option<(u32, Endpoint)>> = Mutex::new(None);

/// Where the one running client answers.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct Endpoint {
    query: SocketAddr,
    osc: SocketAddr,
}

/// The values these parameters have on the avatar now. A name is what follows `/avatar/parameters/`
/// in the parameter's OSC address. Fails unless the avatar is worn and loaded and every parameter is
/// one `apply` could set again; a caller that just switched avatars asks again. The values come under
/// the names asked for, also when VRCFury has renumbered the parameter since (`live_names`).
pub(super) async fn read(avatar: &str, names: &[String]) -> Result<BTreeMap<String, Value>, String> {
    read_from(discover().await?, avatar, names).await
}

/// Sets the parameters, if the avatar is worn and loaded and takes every one of them; else nothing
/// is sent. OSC is not answered, so it succeeds only once VRChat shows the new values. An error
/// after sending (the avatar changed meanwhile, a value was not taken) can leave some of them set.
pub(super) async fn apply(avatar: &str, values: &BTreeMap<String, Value>) -> Result<(), String> {
    apply_tracked(avatar, values).await.map(drop)
}

/// `apply` that also gives the values to apply to undo it, under the names the parameters have now:
/// what the given ones were, and every bool and int of the catalogue the avatar itself changed along
/// with them (one jacket switching another off). Its internal bookkeeping is not among them, nor is
/// a button that let go by itself or a parameter VRChat had no value for yet.
pub(super) async fn apply_tracked(
    avatar: &str,
    values: &BTreeMap<String, Value>,
) -> Result<BTreeMap<String, Value>, String> {
    apply_to(discover, avatar, values, CONFIRM).await
}

async fn read_from(client: Endpoint, avatar: &str, names: &[String]) -> Result<BTreeMap<String, Value>, String> {
    check_request(avatar, names.iter().map(String::as_str))?;
    // While an avatar loads its id can show before its parameters do.
    look(client, avatar, names).await?;
    tokio::time::sleep(SETTLE).await;
    look(client, avatar, names).await
}

async fn look(client: Endpoint, avatar: &str, names: &[String]) -> Result<BTreeMap<String, Value>, String> {
    let tree = wearing(client, avatar).await?;
    live_names(&tree, names.iter().map(|name| (name.as_str(), None)))?
        .into_iter()
        .map(|(live, name)| Ok((name.to_owned(), Parameter::find(&tree, &live)?.value(&live)?)))
        .collect()
}

async fn apply_to(
    find: impl AsyncFn() -> Result<Endpoint, String>,
    avatar: &str,
    values: &BTreeMap<String, Value>,
    confirm: Duration,
) -> Result<BTreeMap<String, Value>, String> {
    check_request(avatar, values.keys().map(String::as_str))?;
    let client = find().await?;
    let earlier = wearing(client, avatar).await?;
    Messages::new(&earlier, &live_values(&earlier, values)?)?;
    tokio::time::sleep(SETTLE).await;
    // Looked up again right before sending: a second client may have started, or this one restarted.
    if find().await? != client {
        return Err("VRChat restarted while the preset was applied".into());
    }
    let tree = wearing(client, avatar).await?;
    let values = live_values(&tree, values)?;
    let messages = Messages::new(&tree, &values)?;
    let mut undo: BTreeMap<String, Value> = values
        .keys()
        .filter_map(|name| Some((name.clone(), Parameter::find(&tree, name).ok()?.value(name).ok()?)))
        .collect();
    // What moved by itself between the two looks, such as an avatar's contacts, says nothing about
    // what the preset does.
    let mut others = controls_of(&tree, avatar);
    let earlier = switches(&earlier);
    others.retain(|name, value| !values.contains_key(name) && earlier.get(name) == Some(value));

    let socket = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).await.map_err(|e| e.to_string())?;
    send(&socket, client, &messages.off).await?;
    if !messages.off.is_empty() && !messages.on.is_empty() {
        tokio::time::sleep(OFF_FIRST).await;
        // The rest must not reach an avatar changed to meanwhile.
        still_wearing(client, avatar, Instant::now() + confirm).await?;
    }
    send(&socket, client, &messages.on).await?;

    let (changed, released) = confirmed(client, avatar, &values, &others, Instant::now() + confirm).await?;
    undo.retain(|name, _| !released.contains(name));
    // Never more than `apply` takes back.
    let room = MAX_PARAMETERS - values.len();
    undo.extend(others.into_iter().filter(|(name, _)| changed.contains_key(name)).take(room));
    Ok(undo)
}

async fn send(socket: &UdpSocket, client: Endpoint, messages: &[Vec<u8>]) -> Result<(), String> {
    for message in messages {
        socket.send_to(message, client.osc).await.map_err(|e| format!("could not send to VRChat: {e}"))?;
    }
    Ok(())
}

/// Waits until VRChat shows the values and the avatar's own drivers have come to rest, and gives
/// those of the `others` that are no longer what they were. The values must hold in two looks in a
/// row, as a driver can take one back a moment later; only when the time is up is one look enough.
/// A button is meant to let go: once it was seen pressed it counts, and those that have let go are
/// given too. Nothing is ever sent again, which would press it twice.
async fn confirmed(
    client: Endpoint,
    avatar: &str,
    values: &BTreeMap<String, Value>,
    others: &BTreeMap<String, Value>,
    until: Instant,
) -> Result<(BTreeMap<String, Value>, BTreeSet<String>), String> {
    let mut pressed = BTreeSet::new();
    let mut held: Option<BTreeMap<String, Value>> = None;
    loop {
        let tree = still_wearing(client, avatar, until).await?;
        let shown = |name: &str| Parameter::find(&tree, name).and_then(|parameter| parameter.value(name));
        let (mut unset, mut released) = (Vec::new(), BTreeSet::new());
        for (name, value) in values {
            if shown(name).is_ok_and(|now| same(&now, value)) {
                if is_button(name) {
                    pressed.insert(name.as_str());
                }
            } else if pressed.contains(name.as_str()) {
                released.insert(name.clone());
            } else {
                unset.push(name.as_str());
            }
        }
        let late = Instant::now() >= until;
        let pause = if unset.is_empty() {
            let mut changed = switches(&tree);
            changed.retain(|name, value| others.get(name).is_some_and(|before| before != value));
            if late && let Some(before) = &held {
                // One that still moves is no effect to undo.
                changed.retain(|name, value| before.get(name) == Some(value));
            }
            if late || held.as_ref() == Some(&changed) {
                return Ok((changed, released));
            }
            held = Some(changed);
            SETTLE
        } else if late {
            return Err(format!("VRChat did not take the new value of {}", unset.join(", ")));
        } else {
            held = None;
            CONFIRM_EVERY
        };
        tokio::time::sleep_until(until.min(Instant::now() + pause)).await;
    }
}

/// `wearing` once something was sent, when a look that fails is no reason to give up: it is taken
/// again until the time is up. Only another avatar ends it at once.
async fn still_wearing(client: Endpoint, avatar: &str, until: Instant) -> Result<Value, String> {
    loop {
        // The look taken when the time is up still gets a moment.
        let limit = until.max(Instant::now() + CONFIRM_EVERY);
        let problem = match tokio::time::timeout_at(limit, get_json(client.query, "/avatar")).await {
            Ok(Ok(tree)) if worn(&tree).is_some() => return check_worn(tree, avatar),
            Ok(Ok(_)) => NOT_LOADED.to_owned(),
            Ok(Err(e)) => e,
            Err(_) => "VRChat's OSCQuery did not answer in time".to_owned(),
        };
        if Instant::now() >= until {
            return Err(problem);
        }
        tokio::time::sleep_until(until.min(Instant::now() + CONFIRM_EVERY)).await;
    }
}

/// The OSC messages that set a preset, those that switch something off apart from the rest.
struct Messages {
    off: Vec<Vec<u8>>,
    on: Vec<Vec<u8>>,
}

impl Messages {
    /// Fails with the reason when one of the values cannot be set on the avatar.
    fn new(tree: &Value, values: &BTreeMap<String, Value>) -> Result<Self, String> {
        let mut messages = Self { off: Vec::new(), on: Vec::new() };
        for (name, value) in values {
            let message = Parameter::find(tree, name)?.message(name, value)?;
            let off = *value == Value::Bool(false) || value.as_f64() == Some(0.0);
            if off { &mut messages.off } else { &mut messages.on }.push(message);
        }
        Ok(messages)
    }
}

/// Every parameter of the avatar that a preset could hold, by name.
fn settable(tree: &Value) -> Vec<(&str, Parameter<'_>)> {
    let mut found = Vec::new();
    let mut stack = vec![&tree["CONTENTS"]["parameters"]];
    while let Some(node) = stack.pop() {
        stack.extend(node["CONTENTS"].as_object().into_iter().flat_map(|children| children.values()));
        if let Some(name) = node["FULL_PATH"].as_str().and_then(|path| path.strip_prefix("/avatar/parameters/"))
            && check_name(name).is_ok()
            && let Ok(parameter) = Parameter::find(tree, name)
        {
            found.push((name, parameter));
        }
    }
    found
}

/// The bools and ints of the avatar that are controls, by the catalogue's rules, and so are worth
/// undoing when its drivers change them. The rest is what the avatar's systems keep for themselves.
fn controls_of(tree: &Value, avatar: &str) -> BTreeMap<String, Value> {
    catalogue::build(tree, avatar, &HashMap::new())
        .into_iter()
        .filter(|control| control.kind != "float")
        .map(|control| (control.key, control.value))
        .collect()
}

/// Whether it is a button of the menu, by the folder its menu path starts with, which the avatar
/// resets once it has acted on it.
fn is_button(name: &str) -> bool {
    untagged(name).map_or(name, |(_, rest)| rest).starts_with("Button/")
}

/// The bools and ints of the avatar, whatever they are for.
fn switches(tree: &Value) -> BTreeMap<String, Value> {
    settable(tree)
        .into_iter()
        .filter(|(_, parameter)| parameter.kind != Kind::Float)
        .filter_map(|(name, parameter)| Some((name.to_owned(), parameter.value(name).ok()?)))
        .collect()
}

/// A name without VRCFury's tags (`VF12_`, or `VF_` with eight random characters), which can be
/// others after every upload of the avatar, and how many it had. None when it has none.
fn untagged(name: &str) -> Option<(usize, &str)> {
    let (mut depth, mut rest) = (0, name);
    while let Some(after) = rest.strip_prefix("VF").and_then(|rest| {
        let numbered = rest.split_once('_').filter(|(n, _)| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()));
        let random = || rest.strip_prefix('_')?.split_once('_').filter(|(id, _)| is_random_tag(id));
        Some(numbered.or_else(random)?.1)
    }) {
        (depth, rest) = (depth + 1, after);
    }
    (depth > 0 && !rest.is_empty()).then_some((depth, rest))
}

fn is_random_tag(id: &str) -> bool {
    id.len() == 8 && id.bytes().all(|b| b.is_ascii_alphanumeric())
}

/// The names these parameters have on the avatar now, each with the one it was asked for by. One
/// VRCFury has renumbered since it was saved is found by the rest of its name, when exactly one
/// parameter, of the value's type if there is a value, has that. What is not found keeps its name,
/// for `Parameter::find` to say so.
fn live_names<'a>(
    tree: &Value,
    wanted: impl Iterator<Item = (&'a str, Option<&'a Value>)>,
) -> Result<BTreeMap<String, &'a str>, String> {
    let mut live = BTreeMap::new();
    let mut all = None;
    for (name, value) in wanted {
        let mut now = name.to_owned();
        if let Some(plain) = untagged(name)
            && Parameter::node(tree, name).is_none()
        {
            let mut matches = all
                .get_or_insert_with(|| settable(tree))
                .iter()
                .filter(|(other, _)| untagged(other) == Some(plain))
                .filter(|(_, parameter)| value.is_none_or(|value| Kind::of(value) == Some(parameter.kind)));
            if let Some((only, _)) = matches.next() {
                if matches.next().is_some() {
                    return Err(format!("several parameters of the avatar could be {name}"));
                }
                now = (*only).to_owned();
            }
        }
        if let Some(other) = live.insert(now, name)
            && other != name
        {
            return Err(format!("{other} and {name} would be the same parameter of the avatar"));
        }
    }
    Ok(live)
}

fn live_values(tree: &Value, values: &BTreeMap<String, Value>) -> Result<BTreeMap<String, Value>, String> {
    let live = live_names(tree, values.iter().map(|(name, value)| (name.as_str(), Some(value))))?;
    Ok(live.into_iter().map(|(now, name)| (now, values[name].clone())).collect())
}

/// Refuses what could never be a preset, before anything is asked of the avatar.
fn check_request<'a>(avatar: &str, names: impl Iterator<Item = &'a str>) -> Result<(), String> {
    if avatar.trim().is_empty() {
        return Err("no avatar was given".into());
    }
    for (index, name) in names.enumerate() {
        if index >= MAX_PARAMETERS {
            return Err(format!("a preset holds at most {MAX_PARAMETERS} parameters"));
        }
        check_name(name)?;
    }
    Ok(())
}

fn check_name(name: &str) -> Result<(), String> {
    // The pattern characters would have one message set several parameters.
    if name.len() > MAX_NAME
        || name.split('/').any(str::is_empty)
        || name.chars().any(|c| c.is_control() || "*?[]{}".contains(c))
    {
        return Err(format!("{name:?} is not a parameter name"));
    }
    if is_transient(name) {
        return Err(format!("{name} is set by VRChat or by tracking and cannot be part of a preset"));
    }
    Ok(())
}

/// Whether the game, a PhysBone or face tracking (VRCFaceTracking's `FT/` and `v2/` names) drives
/// the parameter. An avatar's own contacts and older face tracking names cannot be told from toggles.
fn is_transient(name: &str) -> bool {
    BUILT_IN.contains(&name)
        || PHYS_BONE.iter().any(|suffix| name.ends_with(suffix))
        || name.split('/').rev().skip(1).any(|folder| folder == "FT" || folder == "v2")
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Kind {
    Bool,
    Int,
    Float,
}

impl Kind {
    /// The type a saved value was read as. A whole number is an int, never a float: `checked` always
    /// gives a float as one.
    fn of(value: &Value) -> Option<Self> {
        match value {
            Value::Bool(_) => Some(Kind::Bool),
            Value::Number(n) => Some(if n.is_f64() { Kind::Float } else { Kind::Int }),
            _ => None,
        }
    }

    /// The value as this type, or None when it is of another type or outside what an expression
    /// parameter holds (0 to 255, -1 to 1).
    fn checked(self, value: &Value) -> Option<Value> {
        match self {
            Kind::Bool => value.as_bool().map(Value::from),
            Kind::Int => value.as_u64().filter(|&n| n <= 255).map(Value::from),
            Kind::Float => value.as_f64().filter(|n| (-1.0..=1.0).contains(n)).map(Value::from),
        }
    }
}

/// A parameter as VRChat's tree describes it, one that can be both read and set.
struct Parameter<'a> {
    kind: Kind,
    node: &'a Value,
}

impl<'a> Parameter<'a> {
    fn node(avatar: &'a Value, name: &str) -> Option<&'a Value> {
        std::iter::once("parameters")
            .chain(name.split('/'))
            .try_fold(avatar, |node, part| node.get("CONTENTS")?.get(part))
            .filter(|node| node["FULL_PATH"].as_str() == Some(&address(name)))
    }

    fn find(avatar: &'a Value, name: &str) -> Result<Self, String> {
        let node = Self::node(avatar, name)
            .ok_or_else(|| format!("the avatar has no parameter {name}, or is still loading"))?;
        // OSCQuery's ACCESS: 1 is readable, 2 writable, 3 both.
        if node["ACCESS"].as_u64() != Some(3) {
            return Err(format!("VRChat does not let {name} be read and set"));
        }
        let kind = match node["TYPE"].as_str() {
            Some("T" | "F") => Kind::Bool,
            Some("i") => Kind::Int,
            Some("f") => Kind::Float,
            _ => return Err(format!("{name} is not a bool, int or float")),
        };
        Ok(Self { kind, node })
    }

    fn value(&self, name: &str) -> Result<Value, String> {
        // A value VRChat does not have yet is missing or an empty object.
        self.kind.checked(&self.node["VALUE"][0]).ok_or_else(|| format!("VRChat has no usable value for {name} yet"))
    }

    /// The OSC message that sets it.
    fn message(&self, name: &str, value: &Value) -> Result<Vec<u8>, String> {
        let value = self.kind.checked(value).ok_or_else(|| {
            let wanted = match self.kind {
                Kind::Bool => "true or false",
                Kind::Int => "a whole number from 0 to 255",
                Kind::Float => "a number from -1 to 1",
            };
            format!("{name} takes {wanted}, not {value}")
        })?;
        let mut out = Vec::new();
        push_string(&mut out, &address(name));
        match self.kind {
            // A bool is its type tag alone.
            Kind::Bool => push_string(&mut out, if value == Value::Bool(true) { ",T" } else { ",F" }),
            Kind::Int => {
                push_string(&mut out, ",i");
                out.extend((value.as_i64().unwrap_or_default() as i32).to_be_bytes());
            }
            Kind::Float => {
                push_string(&mut out, ",f");
                out.extend((value.as_f64().unwrap_or_default() as f32).to_be_bytes());
            }
        }
        Ok(out)
    }
}

fn address(name: &str) -> String {
    format!("/avatar/parameters/{name}")
}

/// An OSC string: ended by a NUL and filled with more up to a multiple of four bytes.
fn push_string(out: &mut Vec<u8>, text: &str) {
    out.extend(text.as_bytes());
    out.resize(out.len() + 4 - text.len() % 4, 0);
}

/// Whether the value VRChat shows is the wanted one. Only a float (which `checked` always gives as
/// one) has some room.
fn same(now: &Value, wanted: &Value) -> bool {
    match (now, wanted.as_f64()) {
        (Value::Number(n), Some(wanted)) if n.is_f64() => {
            n.as_f64().is_some_and(|now| (now - wanted).abs() <= FLOAT_TOLERANCE)
        }
        _ => now == wanted,
    }
}

/// VRChat's `/avatar` tree, when the avatar worn is this one. The id and the parameters come in one
/// answer, so they belong together.
async fn wearing(client: Endpoint, avatar: &str) -> Result<Value, String> {
    check_worn(get_json(client.query, "/avatar").await?, avatar)
}

const NOT_LOADED: &str = "VRChat has no avatar loaded yet";

fn worn(tree: &Value) -> Option<&str> {
    tree["CONTENTS"]["change"]["VALUE"][0].as_str().filter(|id| !id.is_empty())
}

fn check_worn(tree: Value, avatar: &str) -> Result<Value, String> {
    match worn(&tree) {
        Some(id) if id == avatar => Ok(tree),
        Some(_) => Err("VRChat wears another avatar".into()),
        None => Err(NOT_LOADED.into()),
    }
}

/// The one VRChat client that runs on this PC.
async fn discover() -> Result<Endpoint, String> {
    let (pid, ports) = tokio::task::spawn_blocking(|| {
        let pid = only_client(&crate::platform::processes_named(crate::game::GAME_PROCESS))?;
        let ports = listeners::listening_ports(pid).map_err(|e| format!("could not look up VRChat's ports: {e}"))?;
        Ok::<_, String>((pid, ports))
    })
    .await
    .map_err(|e| e.to_string())??;
    identify_known(&KNOWN, pid, &ports).await
}

/// `identify`, but the client this process was last found as is asked alone first.
async fn identify_known(known: &Mutex<Option<(u32, Endpoint)>>, pid: u32, ports: &[u16]) -> Result<Endpoint, String> {
    let last = *known.lock().unwrap_or_else(|e| e.into_inner());
    if let Some((owner, client)) = last
        && owner == pid
        && ports.contains(&client.query.port())
        && let Ok(Some((query, info))) = tokio::time::timeout(RIVAL, host_info(client.query.port())).await
        && osc_address(&info).is_ok_and(|osc| Endpoint { query, osc } == client)
    {
        return Ok(client);
    }
    let found = identify(ports).await;
    *known.lock().unwrap_or_else(|e| e.into_inner()) = found.as_ref().ok().map(|&client| (pid, client));
    found
}

fn only_client(pids: &[u32]) -> Result<u32, String> {
    match pids {
        [pid] => Ok(*pid),
        [] => Err("VRChat is not running".into()),
        _ => Err("several VRChat clients are running, and OSC cannot tell which one is meant".into()),
    }
}

/// The one of these ports that is VRChat's OSCQuery server, and the OSC port it names. The game also
/// listens on ports that never answer, so once one has, the others are not waited out.
async fn identify(ports: &[u16]) -> Result<Endpoint, String> {
    let mut answers: FuturesUnordered<_> = ports.iter().map(|&port| host_info(port)).collect();
    let (query, info) = loop {
        match answers.next().await {
            Some(Some(client)) => break client,
            Some(None) => {}
            None => return Err("VRChat's OSC does not answer; is OSC turned on in its action menu?".into()),
        }
    };
    let rival = async {
        while let Some(answer) = answers.next().await {
            if answer.is_some() {
                return true;
            }
        }
        false
    };
    if tokio::time::timeout(RIVAL, rival).await.unwrap_or(false) {
        return Err("several VRChat clients answer, and OSC cannot tell which one is meant".into());
    }
    Ok(Endpoint { query, osc: osc_address(&info)? })
}

/// What the server on this port says of itself, if it is VRChat's.
async fn host_info(port: u16) -> Option<(SocketAddr, Value)> {
    let query = SocketAddr::from((Ipv4Addr::LOCALHOST, port));
    let info = get_json(query, "/?HOST_INFO").await.ok()?;
    info["NAME"].as_str()?.starts_with("VRChat-Client-").then_some((query, info))
}

/// Where the client takes OSC. Only this PC is ever sent to, whatever the answer says.
fn osc_address(info: &Value) -> Result<SocketAddr, String> {
    let ip = match &info["OSC_IP"] {
        // OSCQuery's default is the host that answered.
        Value::Null => Some(Ipv4Addr::LOCALHOST),
        ip => ip.as_str().and_then(|ip| ip.parse().ok()).filter(Ipv4Addr::is_loopback),
    };
    let port = info["OSC_PORT"].as_u64().and_then(|port| u16::try_from(port).ok()).filter(|&port| port != 0);
    let udp = info["OSC_TRANSPORT"].is_null() || info["OSC_TRANSPORT"] == "UDP";
    match (ip, port) {
        (Some(ip), Some(port)) if udp => Ok((ip, port).into()),
        _ => Err("VRChat does not take OSC on this PC's loopback address".into()),
    }
}

async fn get_json(server: SocketAddr, path: &str) -> Result<Value, String> {
    let raw = tokio::time::timeout(REQUEST_TIMEOUT, exchange(server, path))
        .await
        .map_err(|_| "VRChat's OSCQuery did not answer in time".to_owned())?
        .map_err(|e| format!("VRChat's OSCQuery did not answer: {e}"))?;
    match crate::update::parse_response(&raw)? {
        (200, body) => serde_json::from_slice(&body).map_err(|e| format!("VRChat's OSCQuery answer is not JSON: {e}")),
        (status, _) => Err(format!("VRChat's OSCQuery answered {status}")),
    }
}

async fn exchange(server: SocketAddr, path: &str) -> std::io::Result<Vec<u8>> {
    let mut stream = TcpStream::connect(server).await?;
    let request =
        format!("GET {path} HTTP/1.1\r\nHost: {server}\r\nAccept: application/json\r\nConnection: close\r\n\r\n");
    stream.write_all(request.as_bytes()).await?;
    let mut raw = Vec::new();
    stream.take(MAX_ANSWER as u64 + 1).read_to_end(&mut raw).await?;
    if raw.len() > MAX_ANSWER {
        return Err(std::io::Error::other("the answer is too large"));
    }
    Ok(raw)
}

#[cfg(test)]
mod tests {
    use std::sync::Arc;

    use serde_json::json;
    use tokio::net::TcpListener;

    use super::*;

    const AVATAR: &str = "avtr_00000000-0000-0000-0000-000000000001";
    const OTHER: &str = "avtr_00000000-0000-0000-0000-000000000002";

    /// What the fake VRChat has and what it was sent.
    struct State {
        name: &'static str,
        avatar: &'static str,
        /// The avatar worn from the nth look at `/avatar` on.
        switch_at: Option<(usize, &'static str)>,
        looks: usize,
        /// Name, type, access and value.
        parameters: Vec<(&'static str, &'static str, u64, Value)>,
        received: Vec<(String, Value)>,
        deaf: bool,
        /// What the avatar's own drivers do: when the first is set to the value, the second follows.
        drivers: Vec<(&'static str, Value, &'static str, Value)>,
        /// The looks at `/avatar` that get no usable answer.
        broken: std::ops::Range<usize>,
        /// A parameter that is another number at every look.
        restless: Option<&'static str>,
        /// A button, let go once a look has shown it pressed.
        button: Option<&'static str>,
    }

    /// An OSCQuery server and an OSC socket of the test's own on loopback.
    struct Fake {
        client: Endpoint,
        state: Arc<Mutex<State>>,
    }

    impl Fake {
        async fn start() -> Self {
            let http = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).await.unwrap();
            let udp = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).await.unwrap();
            let client = Endpoint { query: http.local_addr().unwrap(), osc: udp.local_addr().unwrap() };
            let state = Arc::new(Mutex::new(State {
                name: "VRChat-Client-ABC123",
                avatar: AVATAR,
                switch_at: None,
                looks: 0,
                parameters: vec![
                    ("Hat", "T", 3, json!(true)),
                    ("Clothes/Color", "i", 3, json!(7)),
                    ("Hue", "f", 3, json!(0.25)),
                    ("Locked", "T", 1, json!(true)),
                    ("Text", "s", 3, json!("a")),
                    ("Loading", "f", 3, json!({})),
                ],
                received: Vec::new(),
                deaf: false,
                drivers: Vec::new(),
                broken: 0..0,
                restless: None,
                button: None,
            }));
            let shown = state.clone();
            tokio::spawn(async move {
                while let Ok((mut stream, _)) = http.accept().await {
                    let mut request = [0; 1024];
                    let read = stream.read(&mut request).await.unwrap_or(0);
                    let request = String::from_utf8_lossy(&request[..read]).into_owned();
                    let body = shown.lock().unwrap().answer(&request, client.osc.port());
                    let body = body.map_or_else(|| "{".to_owned(), |body| body.to_string());
                    let head =
                        format!("HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", body.len());
                    let _ = stream.write_all((head + &body).as_bytes()).await;
                }
            });
            let heard = state.clone();
            tokio::spawn(async move {
                let mut packet = [0; 1024];
                while let Ok(read) = udp.recv(&mut packet).await {
                    heard.lock().unwrap().hear(&packet[..read]);
                }
            });
            Self { client, state }
        }

        fn change(&self, change: impl FnOnce(&mut State)) {
            change(&mut self.state.lock().unwrap());
        }

        fn received(&self) -> Vec<(String, Value)> {
            self.state.lock().unwrap().received.clone()
        }

        async fn read(&self, names: &[&str]) -> Result<BTreeMap<String, Value>, String> {
            read_from(self.client, AVATAR, &names.iter().map(|n| (*n).to_owned()).collect::<Vec<_>>()).await
        }

        async fn apply(&self, values: Value) -> Result<(), String> {
            self.track(values).await.map(drop)
        }

        async fn track(&self, values: Value) -> Result<BTreeMap<String, Value>, String> {
            apply_to(async || Ok(self.client), AVATAR, &map(values), Duration::from_millis(300)).await
        }
    }

    impl State {
        fn answer(&mut self, request: &str, osc_port: u16) -> Option<Value> {
            if request.starts_with("GET /?HOST_INFO ") {
                return Some(json!({
                    "NAME": self.name, "OSC_IP": "127.0.0.1", "OSC_PORT": osc_port, "OSC_TRANSPORT": "UDP",
                }));
            }
            assert!(request.starts_with("GET /avatar "), "{request}");
            self.looks += 1;
            if let Some((_, avatar)) = self.switch_at.filter(|(at, _)| self.looks >= *at) {
                self.avatar = avatar;
            }
            if self.broken.contains(&self.looks) {
                return None;
            }
            if let Some(name) = self.restless {
                self.set(name, json!(self.looks));
            }
            let mut parameters = json!({ "FULL_PATH": "/avatar/parameters", "ACCESS": 0, "CONTENTS": {} });
            for (name, kind, access, value) in &self.parameters {
                let mut node = &mut parameters;
                for part in name.split('/') {
                    node = &mut node["CONTENTS"][part];
                }
                *node = json!({ "FULL_PATH": address(name), "ACCESS": access, "TYPE": kind, "VALUE": [value] });
            }
            if let Some(name) = self.button {
                self.set(name, json!(false));
            }
            Some(json!({ "FULL_PATH": "/avatar", "ACCESS": 0, "CONTENTS": {
                "change": { "FULL_PATH": "/avatar/change", "ACCESS": 1, "TYPE": "s", "VALUE": [self.avatar] },
                "parameters": parameters,
            } }))
        }

        fn set(&mut self, name: &str, value: Value) {
            self.parameters.iter_mut().find(|p| p.0 == name).unwrap().3 = value;
        }

        /// Decoded here on its own terms, so a wrong encoding does not pass by being symmetric.
        fn hear(&mut self, packet: &[u8]) {
            assert_eq!(packet.len() % 4, 0);
            let end = packet.iter().position(|&b| b == 0).unwrap();
            let name = std::str::from_utf8(&packet[..end]).unwrap().strip_prefix("/avatar/parameters/").unwrap();
            let rest = &packet[(end / 4 + 1) * 4..];
            let argument = |rest: &[u8]| <[u8; 4]>::try_from(&rest[4..]).unwrap();
            let value = match &rest[..4] {
                b",T\0\0" => json!(true),
                b",F\0\0" => json!(false),
                b",i\0\0" => json!(i32::from_be_bytes(argument(rest))),
                b",f\0\0" => json!(f32::from_be_bytes(argument(rest))),
                tag => panic!("{tag:?}"),
            };
            self.received.push((name.to_owned(), value.clone()));
            if !self.deaf {
                self.set(name, value.clone());
                for (_, _, other, then) in self.drivers.clone().into_iter().filter(|d| d.0 == name && d.1 == value) {
                    self.set(other, then);
                }
            }
        }
    }

    fn map(values: Value) -> BTreeMap<String, Value> {
        serde_json::from_value(values).unwrap()
    }

    #[tokio::test]
    async fn the_named_parameters_are_read() {
        let fake = Fake::start().await;
        let values = fake.read(&["Hat", "Clothes/Color", "Hue"]).await.unwrap();
        assert_eq!(values, map(json!({ "Hat": true, "Clothes/Color": 7, "Hue": 0.25 })));
        assert!(fake.received().is_empty());
    }

    #[tokio::test]
    async fn every_type_is_set_and_confirmed() {
        let fake = Fake::start().await;
        assert_eq!(fake.apply(json!({ "Hat": false, "Clothes/Color": 255, "Hue": -0.3 })).await, Ok(()));
        assert_eq!(fake.received().len(), 3);
        let now = fake.read(&["Hat", "Clothes/Color", "Hue"]).await.unwrap();
        assert_eq!((&now["Hat"], &now["Clothes/Color"]), (&json!(false), &json!(255)));
        assert!(same(&now["Hue"], &json!(-0.3)));
        // A whole number is a float too, as a preset's JSON may have it.
        assert_eq!(fake.apply(json!({ "Hue": 1 })).await, Ok(()));
    }

    #[tokio::test]
    async fn another_avatar_is_neither_read_nor_changed() {
        let fake = Fake::start().await;
        fake.change(|s| s.avatar = OTHER);
        assert!(fake.read(&["Hat"]).await.unwrap_err().contains("another avatar"));
        assert!(fake.apply(json!({ "Hat": false })).await.unwrap_err().contains("another avatar"));
        // A switch without parameters is checked just the same.
        assert!(fake.apply(json!({})).await.is_err());
        fake.change(|s| s.avatar = "");
        assert!(fake.read(&["Hat"]).await.unwrap_err().contains("no avatar loaded"));
        assert!(fake.received().is_empty());
    }

    #[tokio::test]
    async fn an_avatar_changed_before_sending_gets_nothing() {
        let fake = Fake::start().await;
        fake.change(|s| s.switch_at = Some((2, OTHER)));
        assert!(fake.apply(json!({ "Hat": false })).await.unwrap_err().contains("another avatar"));
        assert!(fake.received().is_empty());
    }

    #[tokio::test]
    async fn an_avatar_changed_after_sending_is_not_a_success() {
        let fake = Fake::start().await;
        fake.change(|s| s.switch_at = Some((3, OTHER)));
        assert!(fake.apply(json!({ "Hat": false })).await.unwrap_err().contains("another avatar"));
    }

    #[tokio::test]
    async fn one_bad_value_keeps_the_whole_preset_from_being_sent() {
        let fake = Fake::start().await;
        for bad in [
            json!({ "Hue": 0.5, "Missing": true }),
            json!({ "Hue": 0.5, "Locked": false }),
            json!({ "Hue": 0.5, "Text": "b" }),
            json!({ "Hue": 0.5, "Hat": 1 }),
            json!({ "Hue": 0.5, "Clothes/Color": 256 }),
            json!({ "Hue": 0.5, "Clothes/Color": 1.5 }),
            json!({ "Hue": 1.5, "Hat": true }),
            json!({ "Hue": null }),
            json!({ "Clothes": true }),
            json!({ "Hue": 0.5, "Viseme": 1 }),
            json!({ "Hue": 0.5, "Clothes/*": 1 }),
        ] {
            assert!(fake.apply(bad.clone()).await.is_err(), "{bad}");
        }
        assert!(fake.received().is_empty());
    }

    #[tokio::test]
    async fn what_cannot_be_set_again_or_has_no_value_is_not_read() {
        let fake = Fake::start().await;
        for name in ["Missing", "Locked", "Text", "Loading"] {
            assert!(fake.read(&["Hat", name]).await.is_err(), "{name}");
        }
    }

    #[tokio::test]
    async fn a_value_vrchat_does_not_take_is_reported() {
        let fake = Fake::start().await;
        fake.change(|s| s.deaf = true);
        let error = fake.apply(json!({ "Hat": false, "Hue": 0.25 })).await.unwrap_err();
        assert!(error.ends_with("the new value of Hat"), "{error}");
    }

    #[tokio::test]
    async fn what_is_switched_off_goes_first() {
        let fake = Fake::start().await;
        fake.change(|s| {
            s.parameters.push(("Zip", "T", 3, json!(true)));
            // Sent by name alone, Zip would come last and take the hue back.
            s.drivers = vec![("Zip", json!(false), "Hue", json!(0.9))];
        });
        let values = json!({ "Clothes/Color": 0, "Hat": true, "Hue": 0.5, "Zip": false });
        assert_eq!(fake.apply(values).await, Ok(()));
        let order: Vec<_> = fake.received().into_iter().map(|(name, _)| name).collect();
        assert_eq!(order, ["Clothes/Color", "Zip", "Hat", "Hue"]);
    }

    #[tokio::test]
    async fn the_rest_of_a_preset_does_not_reach_an_avatar_changed_to_meanwhile() {
        let fake = Fake::start().await;
        fake.change(|s| s.switch_at = Some((3, OTHER)));
        assert!(fake.apply(json!({ "Hat": false, "Hue": 0.5 })).await.unwrap_err().contains("another avatar"));
        assert_eq!(fake.received(), [("Hat".to_owned(), json!(false))]);
    }

    #[tokio::test]
    async fn the_undo_holds_what_the_avatar_changed_along_and_brings_it_back() {
        let fake = Fake::start().await;
        fake.change(|s| {
            s.parameters.push(("Coat", "T", 3, json!(false)));
            s.parameters.push(("Style", "i", 3, json!(2)));
            s.parameters.push(("Untouched", "T", 3, json!(true)));
            s.drivers = vec![
                ("Coat", json!(true), "Hat", json!(false)),
                ("Coat", json!(true), "Style", json!(5)),
                // Neither a float nor what cannot be set again is undone.
                ("Coat", json!(true), "Hue", json!(0.75)),
                ("Coat", json!(true), "Locked", json!(false)),
            ];
        });
        let undo = fake.track(json!({ "Coat": true })).await.unwrap();
        assert_eq!(undo, map(json!({ "Coat": false, "Hat": true, "Style": 2 })));
        fake.track(serde_json::to_value(&undo).unwrap()).await.unwrap();
        assert_eq!(fake.read(&["Coat", "Hat", "Style"]).await.unwrap(), undo);
    }

    #[tokio::test]
    async fn what_moves_by_itself_is_no_part_of_the_undo() {
        let fake = Fake::start().await;
        fake.change(|s| {
            s.parameters.push(("Contact", "i", 3, json!(0)));
            s.restless = Some("Contact");
        });
        assert_eq!(fake.track(json!({ "Hat": false })).await, Ok(map(json!({ "Hat": true }))));
    }

    #[tokio::test]
    async fn an_avatars_bookkeeping_is_no_part_of_the_undo() {
        let fake = Fake::start().await;
        fake.change(|s| {
            s.parameters.push(("Coat", "T", 3, json!(false)));
            s.parameters.push(("Hat_SyncData1", "i", 3, json!(0)));
            s.drivers =
                vec![("Coat", json!(true), "Hat_SyncData1", json!(9)), ("Coat", json!(true), "Hat", json!(false))];
        });
        let undo = fake.track(json!({ "Coat": true })).await.unwrap();
        assert_eq!(undo, map(json!({ "Coat": false, "Hat": true })));
    }

    #[tokio::test]
    async fn a_button_that_lets_go_is_pressed_once_and_counts() {
        let fake = Fake::start().await;
        fake.change(|s| {
            s.parameters.push(("VF3_Button/Undress", "T", 3, json!(false)));
            s.drivers = vec![("VF3_Button/Undress", json!(true), "Hat", json!(false))];
            s.button = Some("VF3_Button/Undress");
        });
        let undo = fake.track(json!({ "VF3_Button/Undress": true })).await;
        // What it did can be undone; the button itself is up again already.
        assert_eq!(undo, Ok(map(json!({ "Hat": true }))));
        assert_eq!(fake.received(), [("VF3_Button/Undress".to_owned(), json!(true))]);
        // One never seen pressed is still no success.
        fake.change(|s| s.deaf = true);
        assert!(fake.apply(json!({ "VF3_Button/Undress": true })).await.unwrap_err().contains("did not take"));
        assert_eq!(fake.received().len(), 2);
    }

    #[tokio::test]
    async fn a_value_the_avatar_takes_back_is_reported() {
        let fake = Fake::start().await;
        fake.change(|s| {
            s.parameters.push(("Coat", "T", 3, json!(false)));
            s.drivers = vec![("Hat", json!(true), "Coat", json!(false))];
        });
        let error = fake.apply(json!({ "Coat": true, "Hat": true })).await.unwrap_err();
        assert!(error.ends_with("the new value of Coat"), "{error}");
    }

    #[tokio::test]
    async fn a_look_that_fails_after_sending_is_taken_again() {
        let fake = Fake::start().await;
        fake.change(|s| s.broken = 3..5);
        assert_eq!(fake.track(json!({ "Hat": false })).await, Ok(map(json!({ "Hat": true }))));
        assert_eq!(fake.received().len(), 1);
        // But not without end, and before anything is sent it is a reason not to.
        fake.change(|s| s.broken = s.looks + 3..usize::MAX);
        assert!(fake.apply(json!({ "Hat": true })).await.unwrap_err().contains("not JSON"));
        assert_eq!(fake.received().len(), 2);
        assert!(fake.apply(json!({ "Hat": false })).await.is_err());
        assert_eq!(fake.received().len(), 2);
    }

    #[tokio::test]
    async fn a_parameter_vrcfury_renumbered_is_found_under_its_saved_name() {
        let fake = Fake::start().await;
        fake.change(|s| {
            s.parameters.push(("VF15_Shirt/Toggle", "T", 3, json!(false)));
            // Another type and another depth are other parameters.
            s.parameters.push(("VF16_Shirt/Toggle", "f", 3, json!(0.5)));
            s.parameters.push(("VF17_VF2_Shirt/Toggle", "T", 3, json!(false)));
            s.parameters.push(("VF20_Size", "i", 3, json!(3)));
        });
        let undo = fake.track(json!({ "VF12_Shirt/Toggle": true })).await.unwrap();
        assert_eq!(undo, map(json!({ "VF15_Shirt/Toggle": false })));
        assert_eq!(fake.received(), [("VF15_Shirt/Toggle".to_owned(), json!(true))]);
        assert_eq!(fake.read(&["VF1_Size"]).await, Ok(map(json!({ "VF1_Size": 3 }))));
        assert_eq!(fake.read(&["VF_a1B2c3D4_Size"]).await, Ok(map(json!({ "VF_a1B2c3D4_Size": 3 }))));
        // Without a value there is no telling the bool from the float.
        assert!(fake.read(&["VF12_Shirt/Toggle"]).await.unwrap_err().contains("several"));
    }

    #[tokio::test]
    async fn a_renumbered_parameter_that_is_not_certain_gets_nothing() {
        let fake = Fake::start().await;
        fake.change(|s| {
            s.parameters.push(("VF5_Shirt", "T", 3, json!(false)));
            s.parameters.push(("VF6_Shirt", "T", 3, json!(false)));
            s.parameters.push(("VF7_Coat", "T", 3, json!(false)));
            s.parameters.push(("VF8_Glow", "f", 3, json!(0.5)));
        });
        for (values, expected) in [
            (json!({ "VF1_Shirt": true }), "several"),
            (json!({ "VF1_Coat": true, "VF7_Coat": true }), "same parameter"),
            (json!({ "VF1_Coat": true, "VF2_Coat": false }), "same parameter"),
            (json!({ "VF1_Coat": 1 }), "no parameter VF1_Coat"),
            (json!({ "VF1_Glow": 1 }), "no parameter VF1_Glow"),
            (json!({ "Coat": true }), "no parameter Coat"),
            (json!({ "VF1_coat": true }), "no parameter VF1_coat"),
            (json!({ "VF_Coat": true }), "no parameter VF_Coat"),
            (json!({ "VF_short_Coat": true }), "no parameter VF_short_Coat"),
            // One that is there is never looked for elsewhere, whatever is wrong with the value.
            (json!({ "VF7_Coat": 1 }), "takes true or false"),
        ] {
            let error = fake.apply(values.clone()).await.unwrap_err();
            assert!(error.contains(expected), "{values}: {error}");
        }
        assert!(fake.received().is_empty());
    }

    #[tokio::test]
    async fn ports_that_never_answer_do_not_hold_up_the_search() {
        let fake = Fake::start().await;
        let silent = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).await.unwrap();
        let ports = [silent.local_addr().unwrap().port(), fake.client.query.port()];
        let started = Instant::now();
        assert_eq!(identify(&ports).await, Ok(fake.client));
        assert!(started.elapsed() < REQUEST_TIMEOUT / 2);
    }

    #[tokio::test]
    async fn the_known_client_is_only_used_while_it_is_still_the_one() {
        let (fake, other) = (Fake::start().await, Fake::start().await);
        let port = fake.client.query.port();
        let known = Mutex::new(None);
        assert_eq!(identify_known(&known, 1, &[port]).await, Ok(fake.client));
        assert_eq!(*known.lock().unwrap(), Some((1, fake.client)));
        // Found alone, without the other one being asked.
        assert_eq!(identify_known(&known, 1, &[port, other.client.query.port()]).await, Ok(fake.client));
        // Another process, a port the game gave up, and a changed OSC port are all looked up anew.
        assert!(identify_known(&known, 2, &[port, other.client.query.port()]).await.is_err());
        assert_eq!(*known.lock().unwrap(), None);
        *known.lock().unwrap() = Some((1, fake.client));
        assert_eq!(identify_known(&known, 1, &[other.client.query.port()]).await, Ok(other.client));
        *known.lock().unwrap() = Some((1, Endpoint { osc: other.client.osc, ..fake.client }));
        assert_eq!(identify_known(&known, 1, &[port]).await, Ok(fake.client));
    }

    #[tokio::test]
    async fn a_client_that_changed_before_sending_gets_nothing() {
        let (fake, other) = (Fake::start().await, Fake::start().await);
        let several = only_client(&[1, 2]).map(|_| fake.client);
        for (then, expected) in [(Ok(other.client), "restarted"), (several, "several")] {
            // The first lookup finds the fake, the one before sending something else.
            let finds = Mutex::new(vec![then, Ok(fake.client)]);
            let find = async || finds.lock().unwrap().pop().unwrap();
            let error = apply_to(find, AVATAR, &map(json!({ "Hat": false })), CONFIRM).await.unwrap_err();
            assert!(error.contains(expected), "{error}");
        }
        assert!(fake.received().is_empty() && other.received().is_empty());
    }

    #[test]
    fn only_a_single_client_is_ever_chosen() {
        assert_eq!(only_client(&[42]), Ok(42));
        assert!(only_client(&[]).unwrap_err().contains("not running"));
        assert!(only_client(&[42, 43]).unwrap_err().contains("several"));
    }

    #[tokio::test]
    async fn vrchat_is_told_from_other_listeners_by_its_host_info() {
        let (game, other) = (Fake::start().await, Fake::start().await);
        other.change(|s| s.name = "VRCFT-1");
        let ports = [other.client.query.port(), game.client.query.port()];
        assert_eq!(identify(&ports).await, Ok(game.client));
        assert!(identify(&ports[..1]).await.is_err());
        assert!(identify(&[]).await.is_err());
        other.change(|s| s.name = "VRChat-Client-DEF456");
        assert!(identify(&ports).await.unwrap_err().contains("several"));
    }

    #[test]
    fn osc_only_goes_to_loopback_over_udp() {
        let at = |info: Value| osc_address(&info).ok().map(|a| a.to_string());
        assert_eq!(at(json!({ "OSC_IP": "127.0.0.1", "OSC_PORT": 9100 })).as_deref(), Some("127.0.0.1:9100"));
        assert_eq!(at(json!({ "OSC_PORT": 9000, "OSC_TRANSPORT": "UDP" })).as_deref(), Some("127.0.0.1:9000"));
        assert_eq!(at(json!({ "OSC_IP": "192.168.1.5", "OSC_PORT": 9000 })), None);
        assert_eq!(at(json!({ "OSC_IP": "127.0.0.1", "OSC_PORT": 9000, "OSC_TRANSPORT": "TCP" })), None);
        assert_eq!(at(json!({ "OSC_IP": "127.0.0.1", "OSC_PORT": 0 })), None);
        assert_eq!(at(json!({ "OSC_IP": "127.0.0.1" })), None);
    }

    #[test]
    fn tracking_and_built_in_parameters_are_no_part_of_a_preset() {
        for name in ["Viseme", "GestureLeft", "VRCEmote", "Tail_IsGrabbed", "Tail_Angle", "FT/v2/JawOpen", "v2/JawOpen"]
        {
            assert!(is_transient(name), "{name}");
        }
        for name in ["Hat", "Clothes/Viseme", "Outfit v2", "Toggles/FT", "Gift/Box"] {
            assert!(!is_transient(name), "{name}");
        }
    }

    #[test]
    fn messages_are_encoded_as_osc() {
        let message = Parameter { kind: Kind::Int, node: &Value::Null }.message("a", &json!(2)).unwrap();
        assert_eq!(message, b"/avatar/parameters/a\0\0\0\0,i\0\0\0\0\0\x02");
    }
}
