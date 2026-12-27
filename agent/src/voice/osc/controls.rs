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

fn boolean(tree: &Value, avatar: &str, spoken: &str) -> Result<(String, bool), &'static str> {
    let mut found = None;
    let mut stack = vec![&tree["CONTENTS"]["parameters"]];
    while let Some(node) = stack.pop() {
        if let Some(children) = node["CONTENTS"].as_object() {
            stack.extend(children.values());
        }
        let Some(name) = node["FULL_PATH"].as_str().and_then(|s| s.strip_prefix("/avatar/parameters/")) else {
            continue;
        };
        if !name.rsplit('/').next().is_some_and(|leaf| leaf.eq_ignore_ascii_case(spoken))
            || check_request(avatar, std::iter::once(name)).is_err()
        {
            continue;
        }
        let Ok(parameter) = Parameter::find(tree, name) else { continue };
        let Some(value) = parameter.value(name).ok().and_then(|v| v.as_bool()) else { continue };
        if found.is_some() {
            return Err("Multiple toggles have that name.");
        }
        found = Some((name.to_owned(), value));
    }
    found.ok_or("No matching writable toggle on this avatar.")
}

pub(in crate::voice) async fn toggle_value(avatar: &str, spoken: &str) -> Result<(String, bool), &'static str> {
    let tree = wearing(discover().await.map_err(|_| "Enable OSC in one running game.")?, avatar)
        .await
        .map_err(|_| "Avatar changed.")?;
    boolean(&tree, avatar, spoken)
}

#[cfg(test)]
mod tests {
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
        assert_eq!(boolean(&tree, "a", "shirt"), Ok(("Shirt".into(), true)));
        assert!(boolean(&tree, "a", "grounded").is_err());
        assert!(boolean(&tree, "a", "shi").is_err());
        tree["CONTENTS"]["parameters"]["CONTENTS"]["other"] = json!({"CONTENTS":{"Shirt":node("other/Shirt")}});
        assert!(boolean(&tree, "a", "shirt").is_err());
    }
}
