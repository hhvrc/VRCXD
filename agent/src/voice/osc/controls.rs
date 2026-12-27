use super::*;

#[derive(Debug, Clone, PartialEq)]
pub(in crate::voice) enum Control {
    Draft(String),
    Height(u16),
    Capture,
    CloseCamera,
}

impl Control {
    fn packet(&self, tree: &Value) -> Result<Vec<u8>, &'static str> {
        let mut out = Vec::new();
        match self {
            Self::Draft(text) => {
                if text.trim().is_empty() || text.encode_utf16().count() > 144 || text.chars().any(char::is_control) {
                    return Err("Invalid chatbox draft.");
                }
                push_string(&mut out, "/chatbox/input");
                // False opens the keyboard. Only the player can post the draft.
                push_string(&mut out, ",sFF");
                push_string(&mut out, text);
            }
            Self::Height(cm) => {
                let fields = &tree["CONTENTS"];
                if !(20..=500).contains(cm) || fields["eyeheightscalingallowed"]["VALUE"][0] != true {
                    return Err("Height scaling is unavailable.");
                }
                let meters = f32::from(*cm) / 100.0;
                for (key, lower) in [("eyeheightmin", true), ("eyeheightmax", false)] {
                    if let Some(bound) = fields[key]["VALUE"][0].as_f64()
                        && (if lower { meters < bound as f32 } else { meters > bound as f32 })
                    {
                        return Err("Height outside the world's menu range.");
                    }
                }
                push_string(&mut out, "/avatar/eyeheight");
                push_string(&mut out, ",f");
                out.extend(meters.to_be_bytes());
            }
            Self::Capture | Self::CloseCamera => {
                let key = if *self == Self::Capture { "Capture" } else { "Close" };
                let node = &tree["CONTENTS"][key];
                let path = format!("/usercamera/{key}");
                if node["FULL_PATH"] != path || !matches!(node["ACCESS"].as_u64(), Some(2 | 3)) {
                    return Err("Camera control unavailable. Open your camera first.");
                }
                push_string(&mut out, &path);
                match node["TYPE"].as_str() {
                    Some("T" | "F") => push_string(&mut out, ",T"),
                    Some("i") => {
                        push_string(&mut out, ",i");
                        out.extend(1_i32.to_be_bytes());
                    }
                    _ => return Err("Unsupported camera control."),
                }
            }
        }
        Ok(out)
    }
}

pub(in crate::voice) async fn send_control(avatar: &str, control: Control) -> Result<String, &'static str> {
    let client = discover().await.map_err(|_| "Enable OSC in one running game.")?;
    let tree = wearing(client, avatar).await.map_err(|_| "Avatar changed.")?;
    let camera = matches!(control, Control::Capture | Control::CloseCamera);
    let tree = if camera {
        get_json(client.query, "/usercamera").await.map_err(|_| "Camera controls unavailable.")?
    } else {
        tree
    };
    let packet = control.packet(&tree)?;
    if discover().await.ok() != Some(client) {
        return Err("Game changed.");
    }
    let socket = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).await.map_err(|_| "OSC unavailable.")?;
    socket.send_to(&packet, client.osc).await.map_err(|_| "Could not send OSC.")?;
    Ok(if matches!(control, Control::Draft(_)) {
        "Sent a draft request to VRChat. You still need to press send."
    } else {
        "Sent to VRChat."
    }
    .into())
}

pub(super) fn parameters(tree: &Value, avatar: &str, kind: Kind) -> Vec<(String, Value)> {
    let mut found = Vec::new();
    let mut stack = vec![&tree["CONTENTS"]["parameters"]];
    while let Some(node) = stack.pop() {
        if let Some(children) = node["CONTENTS"].as_object() {
            stack.extend(children.values());
        }
        let Some(name) = node["FULL_PATH"].as_str().and_then(|s| s.strip_prefix("/avatar/parameters/")) else {
            continue;
        };
        if check_request(avatar, std::iter::once(name)).is_err() {
            continue;
        }
        let Ok(parameter) = Parameter::find(tree, name) else { continue };
        if parameter.kind != kind {
            continue;
        }
        let Ok(value) = parameter.value(name) else { continue };
        found.push((name.to_owned(), value));
    }
    found.sort_by(|a, b| a.0.cmp(&b.0));
    found
}

fn writable(tree: &Value, avatar: &str) -> Vec<(String, bool)> {
    parameters(tree, avatar, Kind::Bool).into_iter().filter_map(|(key, value)| Some((key, value.as_bool()?))).collect()
}

// VRCFury can prefix a parameter several times. Keep the original path for the actual write.
pub(in crate::voice) fn label(name: &str) -> String {
    let mut segments = name.rsplit('/');
    let mut leaf = segments.next().unwrap_or(name);
    // Many menus expose the main switch as Item/Toggle.
    if leaf.eq_ignore_ascii_case("toggle") {
        leaf = segments.next().unwrap_or(leaf);
    }
    let mut parts = leaf.split(['_', '-', ' ']).filter(|s| !s.is_empty()).peekable();
    while parts.peek().is_some_and(|part| {
        part.strip_prefix("VF").is_some_and(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()))
    }) {
        parts.next();
    }
    let mut words: Vec<_> = parts.collect();
    if words.len() > 1 && words[0] == "B" {
        words.remove(0);
    }
    let mut text = String::new();
    let mut lower = false;
    for ch in words.join(" ").chars() {
        if lower && ch.is_uppercase() {
            text.push(' ');
        }
        text.extend(ch.to_lowercase());
        lower = ch.is_lowercase();
    }
    text
}

fn named(key: &str, spoken: &str) -> bool {
    let title = label(key);
    if title.replace(' ', "") == spoken.replace(' ', "") {
        return true;
    }
    // A short creator prefix on a folder is optional, but never match a partial leaf.
    key.to_ascii_lowercase().ends_with("/toggle")
        && title.split_once(' ').is_some_and(|(prefix, item)| prefix.len() <= 3 && item == spoken)
}

fn slider(tree: &Value, avatar: &str, spoken: &str) -> Result<(String, Value), &'static str> {
    let mut options = parameters(tree, avatar, Kind::Float).into_iter().filter(|(key, _)| named(key, spoken));
    let first = options.next().ok_or("No matching writable slider on this avatar.")?;
    if options.next().is_some() {
        return Err("More than one slider matches. Nothing changed.");
    }
    Ok(first)
}

pub(in crate::voice) async fn slider_value(avatar: &str, spoken: &str) -> Result<(String, Value), &'static str> {
    let tree = wearing(discover().await.map_err(|_| "Enable OSC in one running game.")?, avatar)
        .await
        .map_err(|_| "Avatar changed.")?;
    slider(&tree, avatar, spoken)
}

fn candidates(tree: &Value, avatar: &str, spoken: &str) -> Vec<(String, bool)> {
    let all = writable(tree, avatar);
    let exact: Vec<_> = all
        .iter()
        .filter(|(key, _)| key.rsplit('/').next().is_some_and(|leaf| leaf.eq_ignore_ascii_case(spoken)))
        .cloned()
        .collect();
    if !exact.is_empty() {
        return exact;
    }
    all.into_iter().filter(|(key, _)| named(key, spoken)).collect()
}

fn spoken_label(v: &str) -> bool {
    (3..=32).contains(&v.len())
        && v.chars().any(char::is_alphabetic)
        && v.chars().all(|c| c.is_alphanumeric() || c == ' ')
}

/// What the assistant is told it can switch. It takes 48 at most, so the catalogue's order decides
/// which; the words are `label`'s, which `toggle_choices` matches.
fn toggle_labels(tree: &Value, avatar: &str) -> Vec<String> {
    let mut names = Vec::new();
    for control in super::catalogue::build(tree, avatar, &Default::default()) {
        let name = label(&control.key);
        if control.kind == "bool" && spoken_label(&name) && !names.contains(&name) {
            names.push(name);
        }
    }
    names.truncate(48);
    names
}

pub(in crate::voice) async fn live_avatar() -> Option<(String, Value)> {
    tokio::time::timeout(Duration::from_millis(450), async {
        let client = discover().await.ok()?;
        let tree = get_json(client.query, "/avatar").await.ok()?;
        let id = tree["CONTENTS"]["change"]["VALUE"][0].as_str()?;
        if !crate::voice::commands::valid_id(id, "avtr_") {
            return None;
        }
        let names = toggle_labels(&tree, id);
        let name = tree["CONTENTS"]["name"]["VALUE"][0]
            .as_str()
            .unwrap_or("")
            .chars()
            .filter(|c| !c.is_control())
            .take(96)
            .collect::<String>();
        Some((id.to_owned(), serde_json::json!({"name":name,"toggleLabels":names})))
    })
    .await
    .ok()
    .flatten()
}

pub(in crate::voice) async fn toggle_choices(avatar: &str, spoken: &str) -> Result<Vec<(String, bool)>, &'static str> {
    let tree = wearing(discover().await.map_err(|_| "Enable OSC in one running game.")?, avatar)
        .await
        .map_err(|_| "Avatar changed.")?;
    Ok(candidates(&tree, avatar, spoken))
}

pub(in crate::voice) async fn toggle_value(avatar: &str, spoken: &str) -> Result<(String, bool), &'static str> {
    let tree = wearing(discover().await.map_err(|_| "Enable OSC in one running game.")?, avatar)
        .await
        .map_err(|_| "Avatar changed.")?;
    writable(&tree, avatar).into_iter().find(|(key, _)| key == spoken).ok_or("Toggle changed. Try again.")
}

#[cfg(test)]
mod tests {
    #[test]
    fn numeric_parameters_are_not_spoken_controls() {
        assert!(!super::spoken_label("123456"));
        assert!(super::spoken_label("jacket 2"));
    }

    use super::*;
    use serde_json::json;
    #[test]
    fn controls_are_drafts_and_respect_scaling_and_camera_capabilities() {
        let draft = Control::Draft("hello".into()).packet(&Value::Null).unwrap();
        assert!(draft.windows(4).any(|s| s == b",sFF"));
        assert!(Control::Draft("x".repeat(145)).packet(&Value::Null).is_err());
        assert!(Control::Height(150).packet(&Value::Null).is_err());
        let tree = json!({"CONTENTS":{"eyeheightscalingallowed":{"VALUE":[true]},"eyeheightmax":{"VALUE":[2.0]}}});
        assert!(Control::Height(150).packet(&tree).unwrap().ends_with(&1.5_f32.to_be_bytes()));
        assert!(Control::Height(201).packet(&tree).is_err());
        assert!(Control::Capture.packet(&tree).is_err());
        assert!(
            Control::Capture
                .packet(&json!({"CONTENTS":{"Capture":{"FULL_PATH":"/usercamera/Capture","TYPE":"T","ACCESS":3}}}))
                .is_ok()
        );
    }

    #[test]
    fn menus_use_the_item_label_and_percentages_need_a_real_slider() {
        let tree = json!({"CONTENTS":{"parameters":{"CONTENTS":{"VF3_AB_Lantern":{"CONTENTS":{
            "Toggle":{"FULL_PATH":"/avatar/parameters/VF3_AB_Lantern/Toggle","ACCESS":3,"TYPE":"T","VALUE":[false]},
            "GlowAmount":{"FULL_PATH":"/avatar/parameters/VF3_AB_Lantern/GlowAmount","ACCESS":3,"TYPE":"f","VALUE":[0.25]}
        }}}}}});
        assert_eq!(candidates(&tree, "a", "lantern"), [("VF3_AB_Lantern/Toggle".into(), false)]);
        assert!(candidates(&tree, "a", "glow amount").is_empty());
        assert_eq!(slider(&tree, "a", "glow amount").unwrap().1, json!(0.25));
        assert!(slider(&tree, "a", "lantern").is_err());
        assert_eq!(label("VF3_Board/Toggle"), "board");
        assert!(named("VF2_TPose", "t pose"));
    }

    #[test]
    fn the_assistant_hears_of_menu_toggles_before_an_avatars_internals() {
        let mut parameters = serde_json::Map::new();
        let node =
            |name: &str| json!({"FULL_PATH":format!("/avatar/parameters/{name}"),"TYPE":"T","ACCESS":3,"VALUE":[true]});
        for n in 0..60 {
            let name = format!("Extra{n}");
            parameters.insert(name.clone(), node(&name));
        }
        parameters.insert("Aaa_SyncData1".into(), node("Aaa_SyncData1"));
        parameters.insert("Toggle".into(), json!({"CONTENTS":{"Zebra_Hat":node("Toggle/Zebra_Hat")}}));
        let tree = json!({"CONTENTS":{"parameters":{"CONTENTS":parameters}}});
        let names = toggle_labels(&tree, "a");
        assert_eq!((names.len(), names[0].as_str()), (48, "zebra hat"));
        assert!(!names.iter().any(|name| name.contains("sync")));
        // Every word it is told is one the toggle command takes.
        assert!(names.iter().all(|name| candidates(&tree, "a", name).len() == 1));
    }

    #[test]
    fn only_one_exact_writable_bool_can_toggle() {
        let node =
            |name: &str| json!({"FULL_PATH":format!("/avatar/parameters/{name}"),"TYPE":"T","ACCESS":3,"VALUE":[true]});
        let mut tree =
            json!({"CONTENTS":{"parameters":{"CONTENTS":{"Shirt":node("Shirt"),"Grounded":node("Grounded")}}}});
        assert_eq!(candidates(&tree, "a", "shirt"), [("Shirt".into(), true)]);
        assert!(candidates(&tree, "a", "grounded").is_empty());
        assert!(candidates(&tree, "a", "shi").is_empty());
        tree["CONTENTS"]["parameters"]["CONTENTS"]["other"] = json!({"CONTENTS":{"Shirt":node("other/Shirt")}});
        assert_eq!(candidates(&tree, "a", "shirt").len(), 2);
        assert_eq!(label("VF12_VF121_B_Shirt"), "shirt");
        assert_eq!(label("VF12_Jacket_C"), "jacket c");
        assert_eq!(label("VF12_Shirt_Color"), "shirt color");
        let nested = json!({"CONTENTS":{"parameters":{"CONTENTS":{"VF1_B_Sleeves":node("VF1_B_Sleeves"),"VF2_B_Sleeves":node("VF2_B_Sleeves")}}}});
        assert_eq!(candidates(&nested, "a", "sleeves").len(), 2);
    }
}
