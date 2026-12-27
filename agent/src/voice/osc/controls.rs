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
    Ok("Sent to VRChat.".into())
}

fn writable(tree: &Value, avatar: &str) -> Vec<(String, bool)> {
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
        let Some(value) = parameter.value(name).ok().and_then(|v| v.as_bool()) else { continue };
        found.push((name.to_owned(), value));
    }
    found.sort();
    found
}

// VRCFury can prefix a parameter several times. Keep the original path for the actual write.
pub(in crate::voice) fn label(name: &str) -> String {
    let leaf = name.rsplit('/').next().unwrap_or(name);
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
    words.join(" ").to_lowercase()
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
    all.into_iter().filter(|(key, _)| label(key) == spoken).collect()
}

fn spoken_label(v: &str) -> bool {
    (3..=32).contains(&v.len())
        && v.chars().any(char::is_alphabetic)
        && v.chars().all(|c| c.is_alphanumeric() || c == ' ')
}

pub(in crate::voice) async fn live_avatar() -> Option<(String, Value)> {
    tokio::time::timeout(Duration::from_millis(450), async {
        let client = discover().await.ok()?;
        let tree = get_json(client.query, "/avatar").await.ok()?;
        let id = tree["CONTENTS"]["change"]["VALUE"][0].as_str()?;
        if !crate::voice::commands::valid_id(id, "avtr_") {
            return None;
        }
        let mut names: Vec<_> =
            writable(&tree, id).iter().map(|(key, _)| label(key)).filter(|v| spoken_label(v)).collect();
        names.sort();
        names.dedup();
        names.truncate(48);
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
