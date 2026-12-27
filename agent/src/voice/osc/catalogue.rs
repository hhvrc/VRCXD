//! What the worn avatar's controls are called, for commands that name one. The original has no
//! counterpart; the naming rules are V2OSC's (`python/discover.py`, `python/names.py`).
//!
//! Only VRChat's live tree says what can be set and what it is now. The file VRChat saves for an
//! avatar adds the names as its creator wrote them, which the OSC addresses have mangled. Neither is
//! the menu itself, so what looks like a control is kept and an avatar's internal bookkeeping is not.

use std::collections::{HashMap, HashSet};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::sync::LazyLock;

use regex::Regex;
use serde::Serialize;

use super::controls::parameters;
use super::*;

/// One control, the most useful ones first in the list.
#[derive(Debug, Clone, PartialEq, Serialize)]
pub(in crate::voice) struct ControlInfo {
    /// What follows `/avatar/parameters/` in the OSC address, for `apply` and `read`.
    pub key: String,
    /// What to call it. No other control of the avatar has the same one, whatever the case.
    pub label: String,
    /// The folders it is in, outermost first and joined by " › "; empty when there are none.
    pub menu: String,
    /// Other lower case names for it, each of which means only this control.
    pub aliases: Vec<String>,
    /// `bool`, `int` or `float`.
    pub kind: String,
    /// The parameter's own value. When `inverted`, false is what turns the labelled thing on.
    pub value: Value,
    pub inverted: bool,
}

/// VRCFury's tags: a number that differs between uploads, or eight random characters.
static TAGS: LazyLock<Regex> = LazyLock::new(|| pattern(r"^(?:VF\d+_|VF_[A-Za-z0-9]{8}_)+"));
static NUMBER_TAG: LazyLock<Regex> = LazyLock::new(|| pattern(r"^VF\d+_"));
/// Unity's text styling, also as VRChat writes it: `-color=FFFFFF-Hair--color-`.
static STYLE: LazyLock<Regex> = LazyLock::new(|| pattern(r"<[^<>]*>|--color-|-color=#?\w+-"));
/// Creator tags such as `(s-f)`, and the hash Vixen puts after a name.
static CREATOR_TAG: LazyLock<Regex> = LazyLock::new(|| pattern(r"^(?:\([^)]*\)|[A-Za-z]:)\s*|@[0-9a-f]{7}$"));
/// Copies an animator keeps of a control, which even a menu path can have.
static COPY: LazyLock<Regex> = LazyLock::new(|| pattern(r"/(?:Latched|LastSynced)$"));
/// V2OSC's list, then what the ints and floats add to it, which V2OSC leaves out altogether.
static NOISE: LazyLock<Regex> = LazyLock::new(|| {
    pattern(concat!(
        r"CollisionTag|TC_current|^OGB|^pcs/(?:contact|local|output|satisfaction|reset)|^Go/|^State/|^VFH/",
        r"|^VF[ _]|SyncData|SyncIndex|SyncPointer|_Driver|\$synthetic|[Cc]ontact|_CNST_|SPS_PLAYER_ID",
        r"|^APS_(?:Pose|Hand)|HasLoaded|RemoteModeActive|IsLocal|MuteSelf|InStation|Earmuffs|IsOnFriendsList|VRMode",
        r"|^TC_|^TPS_Internal|^ASM/Generated/|^SYNC_|_SYNC_|Synchronizer|Rcv\d*$|/Anim/|AutoDistance|/Current$",
        r"|/Merged_|Depth(?:Others|Self)|Sender[A-Z]|Proximity|Velocity|Smoothing|Proxy$",
        r"|^MemOpt_|^spsll_|PhysboneState|_Detected$|[_/][XYZ][+-]$",
    ))
});
/// "Lip Tracking Active" is just "Lip Tracking": on and off already say the rest.
static STATUS: LazyLock<Regex> = LazyLock::new(|| pattern(r" (?:Active|Activated|Enabled?|(Disabled?))$"));

const NUMBERS: [&str; 10] = ["one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"];
/// Folders that belong to a system on the avatar and not to its look, by the name `group` gives them.
const SYSTEMS: &[&str] = &["APS", "MPB", "PCS", "SPS", "Face Tracking", "Face Emo", "Cn", "Em", "Cnst", "Ik Grab"];

fn pattern(text: &str) -> Regex {
    Regex::new(text).expect("the pattern is a constant")
}

/// The controls of the avatar worn now, which has to be this one. Reads only; a value can have
/// changed by the time it is used, so whoever sets one looks again (`apply` does).
pub(in crate::voice) async fn catalogue(avatar: &str) -> Result<Vec<ControlInfo>, &'static str> {
    if !crate::voice::commands::valid_id(avatar, "avtr_") {
        return Err("Invalid avatar.");
    }
    let client = discover().await.map_err(|_| "Enable OSC in one running game.")?;
    let tree = wearing(client, avatar).await.map_err(|_| "Avatar changed.")?;
    let id = avatar.to_owned();
    // The file only improves the names, so the live tree is enough without it.
    let names = tokio::task::spawn_blocking(move || {
        [crate::config::Config::load(), crate::config::Config::default()]
            .iter()
            .filter_map(|config| config.log_dir())
            .find_map(|folder| saved_names(&folder.join("OSC"), &id))
    })
    .await
    .ok()
    .flatten()
    .unwrap_or_default();
    Ok(build(&tree, avatar, &names))
}

/// The creator's names by key, from the newest file any account on this PC has for the avatar.
fn saved_names(osc: &Path, avatar: &str) -> Option<HashMap<String, String>> {
    let mut files: Vec<(std::time::SystemTime, PathBuf)> = std::fs::read_dir(osc)
        .ok()?
        .flatten()
        .filter_map(|user| {
            let file = user.path().join("Avatars").join(format!("{avatar}.json"));
            let meta = std::fs::metadata(&file).ok().filter(std::fs::Metadata::is_file)?;
            Some((meta.modified().unwrap_or(std::time::UNIX_EPOCH), file))
        })
        .collect();
    files.sort();
    files.iter().rev().find_map(|(_, file)| parse_names(file, avatar))
}

fn parse_names(file: &Path, avatar: &str) -> Option<HashMap<String, String>> {
    let mut raw = Vec::new();
    std::fs::File::open(file).ok()?.take(MAX_ANSWER as u64 + 1).read_to_end(&mut raw).ok()?;
    if raw.len() > MAX_ANSWER {
        return None;
    }
    // VRChat writes a byte order mark, which JSON does not have.
    let data: Value = serde_json::from_slice(raw.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&raw)).ok()?;
    if data["id"] != avatar {
        return None;
    }
    let names = data["parameters"].as_array()?.iter().filter_map(|parameter| {
        let key = parameter["input"]["address"].as_str()?.strip_prefix("/avatar/parameters/")?;
        let name = parameter["name"].as_str().filter(|name| name.len() <= MAX_NAME)?;
        Some((key.to_owned(), name.to_owned()))
    });
    Some(names.collect())
}

struct Item {
    key: String,
    kind: Kind,
    value: Value,
    menu: Vec<String>,
    /// Without the folders that `label` may need to be told from others.
    plain: String,
    label: String,
    inverted: bool,
    /// Its name is a copy of a real menu path, so the words are the creator's own.
    from_menu: bool,
}

/// The catalogue of VRChat's `/avatar` tree, with the creator's names where there are any.
pub(super) fn build(tree: &Value, avatar: &str, names: &HashMap<String, String>) -> Vec<ControlInfo> {
    let found: Vec<_> = [Kind::Bool, Kind::Int, Kind::Float]
        .into_iter()
        .flat_map(|kind| parameters(tree, avatar, kind).into_iter().map(move |(key, value)| (kind, key, value)))
        .collect();
    let present: HashMap<_, _> = found.iter().map(|(kind, key, _)| (key.as_str(), *kind)).collect();
    let kept: Vec<_> = found
        .iter()
        .filter(|(kind, key, _)| !is_copy(key, |inner| present.get(inner) == Some(kind)))
        .filter_map(|(kind, key, value)| {
            let source = names.get(key).unwrap_or(key);
            let bare = TAGS.replace(key, "");
            let path = STYLE.replace_all(&TAGS.replace(source, ""), "").into_owned();
            let from_menu = ["Toggle/", "Radial/", "Button/"].iter().any(|folder| path.starts_with(folder));
            let noise = is_transient(&bare)
                || COPY.is_match(&bare)
                || (!from_menu && (NOISE.is_match(&bare) || NOISE.is_match(&path)));
            (!noise).then_some((*kind, key, value, path, from_menu))
        })
        .collect();

    // "APS_HideBody" and its siblings share a system's prefix, which makes a good folder.
    let mut heads: HashMap<&str, usize> = HashMap::new();
    for (.., path, _) in &kept {
        if let Some((head, _)) = path.split_once('_').filter(|_| !path.contains('/')) {
            *heads.entry(head).or_default() += 1;
        }
    }
    let mut items: Vec<Item> = kept
        .iter()
        .filter_map(|(kind, key, value, path, from_menu)| {
            let (menu, plain) = place(path, |head| head.len() > 1 && heads.get(head).is_some_and(|n| *n >= 3))?;
            Some(Item {
                key: (*key).clone(),
                kind: *kind,
                value: (*value).clone(),
                label: plain.clone(),
                menu,
                plain,
                inverted: false,
                from_menu: *from_menu,
            })
        })
        .collect();

    drop_status_words(&mut items);
    tell_apart(&mut items);
    items.sort_by_cached_key(|item| {
        (rank(item), item.menu.join("/").to_lowercase(), item.label.to_lowercase(), item.key.clone())
    });
    number(&mut items);
    let aliases = aliases(&items);
    items
        .into_iter()
        .zip(aliases)
        .map(|(item, aliases)| ControlInfo {
            key: item.key,
            label: item.label,
            menu: item.menu.join(" › "),
            aliases,
            kind: match item.kind {
                Kind::Bool => "bool",
                Kind::Int => "int",
                Kind::Float => "float",
            }
            .into(),
            value: item.value,
            inverted: item.inverted,
        })
        .collect()
}

/// VRCFury repeats a parameter with one more tag in front (`VF83_VF67_Hat` of `VF67_Hat`). Two that
/// differ in the tag alone (`VF1_Hat`, `VF2_Hat`) are two controls, and both stay.
fn is_copy(key: &str, present: impl Fn(&str) -> bool) -> bool {
    let mut inner = key;
    while let Some(tag) = NUMBER_TAG.find(inner) {
        inner = &inner[tag.end()..];
        if present(inner) {
            return true;
        }
    }
    false
}

/// The folders and the name in a parameter's path, or None when nothing in it can be said.
fn place(path: &str, is_system: impl Fn(&str) -> bool) -> Option<(Vec<String>, String)> {
    let mut parts: Vec<&str> = path.split('/').filter(|part| !part.trim().is_empty()).collect();
    // Vixen's own folders: Vixen/input/_Toggles_/Toggles/Clothes/Dress@0f8e6ae.
    if parts.starts_with(&["Vixen", "input"]) {
        parts.drain(..2);
        parts.retain(|part| !(part.len() > 1 && part.starts_with('_') && part.ends_with('_')));
    }
    let mut leaf = parts.pop()?;
    if parts.is_empty()
        && let Some((head, rest)) = leaf.split_once('_')
        && !clean(rest).is_empty()
        && (is_filler(head) || is_system(head))
    {
        parts.push(head);
        leaf = rest;
    }
    let mut menu: Vec<String> =
        parts.into_iter().map(group).filter(|name| !name.is_empty() && !is_filler(name)).collect();
    let mut name = clean(leaf);
    // Many menus expose the main switch as Item/Toggle.
    if (name.is_empty() || is_filler(&name))
        && let Some(folder) = menu.pop()
    {
        name = folder;
    } else if is_property(&name)
        && let Some(folder) = menu.last()
    {
        name = join(std::slice::from_ref(folder), &name);
    }
    name.chars().any(char::is_alphabetic).then_some((menu, name))
}

/// "(s-b)ShoulderPadL" as "Shoulder Pad Left".
fn clean(text: &str) -> String {
    let text = CREATOR_TAG.replace_all(text.trim(), "");
    let mut spaced = String::new();
    let mut before = ' ';
    let mut chars = text.chars().filter(|c| !matches!(c, '\'' | '’')).peekable();
    while let Some(c) = chars.next() {
        // The last capital of several starts the next word: DPSMouth, TPose.
        let ends_capitals = before.is_uppercase() && chars.peek().is_some_and(|next| next.is_lowercase());
        if (c.is_uppercase() && (before.is_lowercase() || ends_capitals))
            || (before.is_alphabetic() && c.is_ascii_digit())
        {
            spaced.push(' ');
        }
        spaced.push(if c.is_alphanumeric() || matches!(c, '&' | '+') { c } else { ' ' });
        before = c;
    }
    let mut words: Vec<&str> = spaced.split_whitespace().collect();
    // As `label` does: a prefix some creators give every bool.
    if words.len() > 1 && words[0] == "B" {
        words.remove(0);
    }
    if words.len() > 1
        && let Some(last) = words.last_mut()
    {
        *last = match *last {
            "L" => "Left",
            "R" => "Right",
            other => other,
        };
    }
    let name = words.into_iter().map(capitalized).collect::<Vec<_>>().join(" ");
    match name.as_str() {
        "C Eyes" => "Eye Color".into(),
        "Furcoat" => "Fur Coat".into(),
        "Physbones" => "Phys Bones".into(),
        "Sps Plug" => "Plug".into(),
        _ => name,
    }
}

fn capitalized(word: &str) -> String {
    let mut chars = word.chars();
    chars
        .next()
        .map(|first| first.to_uppercase().chain(chars.flat_map(char::to_lowercase)).collect())
        .unwrap_or_default()
}

/// A folder's name. "TOP Menu" is "Top", and the main menu is no folder at all.
fn group(text: &str) -> String {
    let name = clean(text);
    let name = name.strip_suffix(" Menu").unwrap_or(&name);
    match name.to_lowercase().as_str() {
        "aps" | "mpb" | "pcs" | "sps" => name.to_uppercase(),
        "ft" => "Face Tracking".into(),
        "shf" | "sh f" => "Shadow Field".into(),
        "main" | "menu" => String::new(),
        _ => name.into(),
    }
}

/// Words that say nothing by themselves. "Off" and "Disabled" are not among them: the folder's name
/// would then mean the opposite.
fn is_filler(name: &str) -> bool {
    let name = name.to_lowercase();
    matches!(
        name.strip_suffix('s').unwrap_or(&name),
        "toggle"
            | "enable"
            | "enabled"
            | "active"
            | "activated"
            | "on"
            | "switch"
            | "button"
            | "bool"
            | "radial"
            | "slider"
    )
}

/// Words that need to say of what, even when only one control on the avatar has them.
fn is_property(name: &str) -> bool {
    matches!(
        name.to_lowercase().as_str(),
        "alpha"
            | "amount"
            | "brightness"
            | "color"
            | "colour"
            | "disable"
            | "disabled"
            | "emission"
            | "glow"
            | "hue"
            | "intensity"
            | "left"
            | "length"
            | "off"
            | "opacity"
            | "right"
            | "sat"
            | "saturation"
            | "scale"
            | "shape"
            | "size"
            | "strength"
            | "value"
    )
}

/// The name with these folders in front, without saying a word twice.
fn join(folders: &[String], name: &str) -> String {
    let (last, rest) = match folders.split_last() {
        Some((last, rest)) if format!("{} ", spoken(name)).starts_with(&format!("{} ", spoken(last))) => (None, rest),
        Some((last, rest)) => (Some(last), rest),
        None => (None, folders),
    };
    rest.iter().chain(last).map(String::as_str).chain([name]).collect::<Vec<_>>().join(" ")
}

/// Shortens "Visemes Enabled" to "Visemes". A "Disabled" one then works the other way round.
fn drop_status_words(items: &mut [Item]) {
    let short: Vec<_> = items
        .iter()
        .map(|item| {
            let end = STATUS.find(&item.plain).map_or(item.plain.len(), |found| found.start());
            if item.kind == Kind::Bool && &item.plain[..end] != "Is" { &item.plain[..end] } else { &item.plain }
                .to_owned()
        })
        .collect();
    let mut taken: HashMap<String, usize> = HashMap::new();
    for name in &short {
        *taken.entry(spoken(name)).or_default() += 1;
    }
    for (item, name) in items.iter_mut().zip(short) {
        // A real menu's words stay as they are, and so does a name that would then mean two things.
        if item.from_menu || name == item.plain || taken[&spoken(&name)] > 1 {
            continue;
        }
        item.inverted = STATUS.captures(&item.plain).is_some_and(|found| found.get(1).is_some());
        item.label.clone_from(&name);
        item.plain = name;
    }
}

/// Puts folders in front of names that several of them share.
fn tell_apart(items: &mut [Item]) {
    // "Left Arm" and "Right Arm" can need a folder further up, if that is enough to part them.
    for depth in 1..=3 {
        let mut groups: HashMap<String, Vec<usize>> = HashMap::new();
        for (index, item) in items.iter().enumerate() {
            groups.entry(spoken(&item.label)).or_default().push(index);
        }
        for group in groups.into_values() {
            if group.iter().map(|&i| &items[i].menu).collect::<HashSet<_>>().len() < 2 {
                continue;
            }
            let longer: Vec<_> = group
                .into_iter()
                .filter(|&i| !items[i].menu.is_empty())
                .map(|i| (i, join(&items[i].menu[items[i].menu.len().saturating_sub(depth)..], &items[i].plain)))
                .collect();
            let menus = longer.iter().map(|(i, _)| &items[*i].menu).collect::<HashSet<_>>().len();
            let labels = longer.iter().map(|(_, label)| spoken(label)).collect::<HashSet<_>>().len();
            if depth == 1 || labels == menus {
                for (index, label) in longer {
                    items[index].label = label;
                }
            }
        }
    }
}

/// Lower is more useful: real menu entries, then what looks like one, then the rest. A reader with
/// little room takes the first ones.
fn rank(item: &Item) -> u8 {
    let mut words = item.label.split(' ').filter(|word| !word.bytes().all(|b| b.is_ascii_digit()));
    if words.all(|word| is_filler(word) || word.chars().count() < 2) {
        5
    } else if item.from_menu {
        0
    } else if item.menu.first().is_some_and(|folder| SYSTEMS.contains(&folder.as_str())) {
        4
    } else if item.kind != Kind::Bool {
        3
    } else if item.menu.is_empty() {
        2
    } else {
        1
    }
}

/// Numbers the names that are still the same, the more useful control keeping the plain one.
fn number(items: &mut [Item]) {
    let mut taken: HashSet<String> = items.iter().map(|item| spoken(&item.label)).collect();
    let mut seen = HashSet::new();
    for item in items {
        if seen.insert(spoken(&item.label)) {
            continue;
        }
        let free = (2..).map(|n| format!("{} {n}", item.label)).find(|label| taken.insert(spoken(label)));
        item.label = free.expect("there is always a next number");
    }
}

/// How a name is compared and said: lower case words and nothing else.
fn spoken(text: &str) -> String {
    let text = text.to_lowercase().replace('&', " and ");
    text.split(|c: char| !c.is_alphanumeric() && c != '+').filter(|word| !word.is_empty()).collect::<Vec<_>>().join(" ")
}

fn aliases(items: &[Item]) -> Vec<Vec<String>> {
    let labels: HashSet<String> = items.iter().map(|item| spoken(&item.label)).collect();
    let mut all: Vec<Vec<String>> = items
        .iter()
        .map(|item| {
            let mut names = vec![spoken(&item.plain), spoken(&join(&item.menu, &item.plain))];
            names.extend(item.menu.last().map(|folder| spoken(&join(std::slice::from_ref(folder), &item.plain))));
            // The name the other voice commands know it by; "hat disabled" would say the opposite.
            if !item.inverted {
                names.push(label(&item.key));
            }
            let in_words = |name: &str| {
                let word = |word: &str| {
                    let number = word.parse::<usize>().ok().and_then(|n| NUMBERS.get(n.checked_sub(1)?).copied());
                    number.map_or_else(|| word.to_owned(), str::to_owned)
                };
                name.split(' ').map(word).collect::<Vec<_>>().join(" ")
            };
            names.push(in_words(&spoken(&item.label)));
            names.sort();
            names.dedup();
            names.retain(|name| {
                name.chars().any(char::is_alphabetic)
                    && name.chars().count() <= 64
                    && name.chars().all(|c| c.is_alphanumeric() || c == ' ')
                    && !labels.contains(name)
                    && !is_filler(name)
            });
            names
        })
        .collect();
    let mut uses: HashMap<String, usize> = HashMap::new();
    for name in all.iter().flatten() {
        *uses.entry(name.clone()).or_default() += 1;
    }
    for names in &mut all {
        names.retain(|name| uses[name] == 1);
    }
    all
}

#[cfg(test)]
mod tests {
    use serde_json::json;

    use super::*;

    const AVATAR: &str = "avtr_00000000-0000-0000-0000-000000000001";

    /// VRChat's tree with these parameters: name, OSC type and value.
    fn tree(parameters: &[(&str, &str, Value)]) -> Value {
        let mut root = json!({"CONTENTS": {"parameters": {"CONTENTS": {}}}});
        for (name, kind, value) in parameters {
            let mut node = &mut root["CONTENTS"]["parameters"];
            for part in name.split('/') {
                node = &mut node["CONTENTS"][part];
            }
            node["FULL_PATH"] = json!(address(name));
            node["TYPE"] = json!(kind);
            node["ACCESS"] = json!(3);
            node["VALUE"] = json!([value]);
        }
        root
    }

    fn bools(names: &[&str]) -> Vec<ControlInfo> {
        let parameters: Vec<_> = names.iter().map(|name| (*name, "F", json!(false))).collect();
        build(&tree(&parameters), AVATAR, &HashMap::new())
    }

    fn labels(controls: &[ControlInfo]) -> Vec<&str> {
        controls.iter().map(|control| control.label.as_str()).collect()
    }

    fn of<'a>(controls: &'a [ControlInfo], key: &str) -> &'a ControlInfo {
        controls.iter().find(|control| control.key == key).unwrap_or_else(|| panic!("{key} is not listed"))
    }

    #[test]
    fn names_read_as_v2osc_reads_them() {
        assert_eq!(clean("(s-b)ShoulderPadL"), "Shoulder Pad Left");
        assert_eq!(clean("Bottomless_Crop@0f8e6ae"), "Bottomless Crop");
        assert_eq!(clean("B_Shirt2"), "Shirt 2");
        assert_eq!(clean("TPose"), "T Pose");
        assert_eq!(clean("DPSMouth"), "Dps Mouth");
        assert_eq!(group("TOP Menu"), "Top");
        assert_eq!(group("aps"), "APS");
        assert_eq!(join(&["Hair".into()], "Hair Hue"), "Hair Hue");
    }

    #[test]
    fn copies_and_bookkeeping_are_left_out() {
        let controls = bools(&[
            "VF67_Feet/Paws",
            "VF83_VF67_Feet/Paws",
            "Hat",
            "VF57_Hat",
            "Toggle/Top_Menu/Dress",
            "VF57_Toggle/Top_Menu/Dress",
            "Toggle/Top_Menu/Dress/Latched",
            "Go/Jump",
            "Tail_IsGrabbed",
            "VF83_SyncData1",
            "VF57_FT/Debug",
            "VF_3.8.2",
            "VF9_",
            "123456",
        ]);
        let keys: Vec<_> = controls.iter().map(|control| control.key.as_str()).collect();
        assert_eq!(keys, ["Toggle/Top_Menu/Dress", "VF67_Feet/Paws", "Hat"]);
        assert_eq!(controls[0].menu, "Top");
    }

    #[test]
    fn controls_that_differ_in_the_tag_alone_both_stay() {
        let controls = bools(&["VF1_B_Sleeves", "VF2_B_Sleeves", "Sleeves_2"]);
        let mut found = labels(&controls);
        found.sort();
        assert_eq!(found, ["Sleeves", "Sleeves 2", "Sleeves 3"]);
        assert!(controls.iter().all(|control| !control.aliases.contains(&"sleeves".into())));
    }

    #[test]
    fn a_disabled_switch_is_inverted_and_keeps_its_raw_value() {
        let controls = build(
            &tree(&[("VisemesEnable", "T", json!(true)), ("ExpressionsDisabled", "T", json!(true))]),
            AVATAR,
            &HashMap::new(),
        );
        let visemes = of(&controls, "VisemesEnable");
        assert_eq!((visemes.label.as_str(), visemes.inverted), ("Visemes", false));
        assert_eq!(visemes.aliases, ["visemes enable"]);
        let expressions = of(&controls, "ExpressionsDisabled");
        assert_eq!((expressions.label.as_str(), expressions.inverted), ("Expressions", true));
        assert_eq!(expressions.value, json!(true));
        assert!(expressions.aliases.is_empty(), "{:?}", expressions.aliases);

        // Two switches for one thing keep the words that tell them apart, and so does a real menu.
        let both = bools(&["Hat", "HatDisabled", "Toggle/Coat_Disabled"]);
        assert_eq!(labels(&both), ["Coat Disabled", "Hat", "Hat Disabled"]);
        assert!(both.iter().all(|control| !control.inverted));
        let folder = bools(&["Clothes/Shirt/Disabled"]);
        assert_eq!((folder[0].label.as_str(), folder[0].inverted), ("Shirt", true));
    }

    #[test]
    fn folders_name_main_switches_and_tell_shared_names_apart() {
        let controls = bools(&[
            "Acc/Choker/Toggle",
            "Acc/Choker/Black",
            "Body/Tattoos/Black",
            "Body/Left/Arm",
            "Body/Right/Arm",
            "toggle_nice_pants",
            "APS_HideBody",
            "APS_AllowGrab",
            "APS_LockHandle",
        ]);
        let choker = of(&controls, "Acc/Choker/Toggle");
        assert_eq!((choker.label.as_str(), choker.menu.as_str()), ("Choker", "Acc"));
        assert_eq!(of(&controls, "Acc/Choker/Black").label, "Choker Black");
        assert_eq!(of(&controls, "Acc/Choker/Black").menu, "Acc › Choker");
        assert_eq!(of(&controls, "Body/Tattoos/Black").label, "Tattoos Black");
        assert_eq!(of(&controls, "Body/Left/Arm").label, "Left Arm");
        assert_eq!(of(&controls, "toggle_nice_pants").label, "Nice Pants");
        let system = of(&controls, "APS_HideBody");
        assert_eq!((system.label.as_str(), system.menu.as_str()), ("Hide Body", "APS"));
        assert_eq!(system.aliases, ["aps hide body"]);
        assert!(controls.iter().all(|control| !control.aliases.iter().any(|a| a == "black" || a == "arm")));
    }

    #[test]
    fn numbers_keep_their_type_and_say_what_they_change() {
        let controls = build(
            &tree(&[
                ("Clothes/Coat/Hue", "f", json!(0.25)),
                ("Radial/Hair_Menu/Length", "f", json!(0.5)),
                ("Outfit", "i", json!(7)),
                ("Hat", "T", json!(true)),
                ("Wings/LastSynced", "f", json!(0.5)),
                ("Plug/Depth/Merged_SenderLossyScaleY", "f", json!(0.5)),
            ]),
            AVATAR,
            &HashMap::new(),
        );
        assert_eq!(labels(&controls), ["Hair Length", "Hat", "Outfit", "Coat Hue"]);
        assert_eq!((controls[2].kind.as_str(), &controls[2].value), ("int", &json!(7)));
        assert_eq!((controls[3].kind.as_str(), &controls[3].value), ("float", &json!(0.25)));
        assert_eq!(
            serde_json::to_value(&controls[1]).unwrap(),
            json!({"key":"Hat","label":"Hat","menu":"","aliases":[],"kind":"bool","value":true,"inverted":false})
        );
    }

    #[test]
    fn useful_labels_come_first_and_digits_can_be_said() {
        let controls = bools(&[
            "Toggle3",
            "APS_LockHandle",
            "APS_AllowGrab",
            "APS_FixBody",
            "Jacket2",
            "Clothes/Hat",
            "Toggle/Boots",
        ]);
        assert_eq!(labels(&controls)[..4], ["Boots", "Hat", "Jacket 2", "Allow Grab"]);
        assert_eq!(controls[2].aliases, ["jacket two", "jacket2"]);
        assert_eq!(controls.last().unwrap().label, "Toggle 3");
    }

    #[test]
    fn styled_menu_names_read_the_same_with_and_without_the_file() {
        let key = "Toggle/-color=FFFFFF-Mats_&_More--color-_Menu/FullLip";
        let live = bools(&[key]);
        assert_eq!((live[0].label.as_str(), live[0].menu.as_str()), ("Full Lip", "Mats & More"));
        let names = HashMap::from([(key.into(), "Toggle/<color=#FFFFFF>Mats & More</color> Menu/FullLip".into())]);
        assert_eq!(build(&tree(&[(key, "F", json!(false))]), AVATAR, &names), live);
    }

    #[test]
    fn the_newest_readable_file_of_this_avatar_gives_the_names() {
        let dir = tempfile::tempdir().unwrap();
        let write = |user: &str, id: &str, name: &str, age: u64| {
            let folder = dir.path().join(user).join("Avatars");
            std::fs::create_dir_all(&folder).unwrap();
            let path = folder.join(format!("{AVATAR}.json"));
            let data = json!({"id":id,"parameters":[
                {"name":name,"input":{"address":"/avatar/parameters/Hat_A","type":"Bool"}},
                {"name":"Read only","output":{"address":"/avatar/parameters/Seen","type":"Bool"}},
                {"name":"Jump","input":{"address":"/input/Jump","type":"Int"}},
            ]});
            std::fs::write(&path, format!("\u{feff}{data}")).unwrap();
            let time = std::time::SystemTime::now() - std::time::Duration::from_secs(age);
            std::fs::File::options().write(true).open(path).unwrap().set_modified(time).unwrap();
        };
        assert!(saved_names(&dir.path().join("missing"), AVATAR).is_none());
        write("usr_a", AVATAR, "Old hat", 60);
        write("usr_b", AVATAR, "New hat", 30);
        write("usr_c", "avtr_other", "Wrong hat", 0);
        let names = saved_names(dir.path(), AVATAR).unwrap();
        assert_eq!(names, HashMap::from([("Hat_A".into(), "New hat".into())]));
        // What the file lists but the game does not show is no control.
        let controls = build(&tree(&[("Hat_A", "F", json!(false))]), AVATAR, &names);
        assert_eq!(labels(&controls), ["New Hat"]);
        assert_eq!(controls[0].aliases, ["hat a"]);
        assert!(build(&tree(&[]), AVATAR, &names).is_empty());
    }
}
