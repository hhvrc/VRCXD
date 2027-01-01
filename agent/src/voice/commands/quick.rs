//! Spoken control requests are matched in full on this PC. Only the original transcript reaches here.
use super::*;

pub(super) fn without_request(words: &str) -> &str {
    let mut words = words;
    while let Some((first, rest)) = words.split_once(' ') {
        if !matches!(first.trim_end_matches(','), "hey" | "claude" | "ok" | "okay" | "please") {
            break;
        }
        words = rest.trim_start();
    }
    ["can you ", "could you ", "would you "].iter().find_map(|p| words.strip_prefix(p)).unwrap_or(words)
}

// Preserve the original casing, punctuation and spacing of dictated text.
fn draft(original: &str) -> Option<Action> {
    let trimmed = original.trim();
    let lower = trimmed.to_ascii_lowercase();
    let mut rest = without_request(&lower);
    rest = rest.strip_prefix("please ").unwrap_or(rest);
    let text = if let Some(body) = rest.strip_prefix("draft chatbox ") {
        &trimmed[trimmed.len() - body.len()..]
    } else {
        let rest = rest.trim_end_matches(['.', '?', '!']);
        let rest = rest.strip_suffix(" please").unwrap_or(rest).trim_end_matches(',');
        let verb = ["type ", "write ", "put ", "draft "].iter().find(|v| rest.starts_with(**v))?;
        let body = &rest[verb.len()..];
        let (msg, destination) = body
            .rsplit_once(" in ")
            .into_iter()
            .chain(body.rsplit_once(" into "))
            .max_by_key(|(text, _)| text.len())?;
        let destination =
            destination.strip_prefix("my ").or_else(|| destination.strip_prefix("the ")).unwrap_or(destination);
        if !matches!(destination, "chatbox" | "chat box" | "text box" | "textbox") {
            return None;
        }
        let start = lower.find(rest)? + verb.len();
        &trimmed[start..start + msg.len()]
    }
    .trim();
    (!text.is_empty() && text.encode_utf16().count() <= 144 && !text.chars().any(char::is_control))
        .then(|| Action::Control(osc::Control::Draft(text.into())))
}

fn percentage(original: &str) -> Option<Action> {
    let lower = original.trim().trim_end_matches(['.', '?', '!']).to_ascii_lowercase();
    let rest = without_request(&lower);
    let rest = rest.strip_prefix("please ").unwrap_or(rest);
    let rest = rest.strip_suffix(" please").unwrap_or(rest);
    let raw = rest.strip_suffix('%').or_else(|| rest.strip_suffix(" percent"))?.trim_end();
    let (name, amount) = raw.rsplit_once(" to ")?;
    if !amount.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    let level = amount.parse::<u8>().ok()?;
    let name = name.strip_prefix("set ").unwrap_or(name);
    let name = discovery::plain(name.strip_prefix("my ").or_else(|| name.strip_prefix("the ")).unwrap_or(name));
    (valid_name(&name) && level <= 100).then_some(Action::Level(name, level))
}

pub(super) fn parse(words: &str, original: &str) -> Option<Action> {
    let words = without_request(words);
    let words = words.strip_prefix("please ").unwrap_or(words);
    if let Some(action) = draft(original) {
        return Some(action);
    }
    if guard::refusal(original).is_some() {
        return None;
    }
    if let Some(action) = percentage(original) {
        return Some(action);
    }
    let normalized = words.replace("homeworld", "home world");
    let expanded = if original.to_ascii_lowercase().contains("invite+") {
        normalized.replace("invite to", "invite plus to").replace("invite at", "invite plus at")
    } else {
        normalized
    };
    let words = expanded.as_str();
    match words {
        "take a photo" | "take a picture" => return Some(Action::Control(osc::Control::Capture)),
        "close camera" | "close the camera" => return Some(Action::Control(osc::Control::CloseCamera)),
        "open invite plus at home"
        | "open an invite plus at home"
        | "open invite plus home"
        | "open an invite plus to my home world"
        | "open up an invite plus to my home world"
        | "open invite plus to my home world" => return Some(Action::Home(None)),
        _ => {}
    }
    if let Some(group) = words.strip_prefix("open group plus at home for ").filter(|g| valid_name(g)) {
        return Some(Action::Home(Some(group.into())));
    }
    if let Some(cm) = words
        .strip_prefix("set eye height to ")
        .and_then(|s| s.strip_suffix(" centimeters").or_else(|| s.strip_suffix(" cm")))
    {
        // A missed decimal point must never turn 1.5 into 15 metres.
        if original
            .contains(['.', ','])
            .then_some(original.trim_end_matches('.'))
            .is_some_and(|s| s.contains(['.', ',']))
        {
            return None;
        }
        let height = cm.parse::<u16>().ok()?;
        return (20..=500).contains(&height).then_some(Action::Control(osc::Control::Height(height)));
    }
    let (name, desired) =
        if let Some(name) = words.strip_prefix("turn on ").or_else(|| words.strip_prefix("toggle on ")) {
            (name, Some(true))
        } else if let Some(name) = words.strip_prefix("turn off ").or_else(|| words.strip_prefix("toggle off ")) {
            (name, Some(false))
        } else {
            let rest = words.strip_prefix("toggle ").or_else(|| words.strip_prefix("turn "))?;
            if let Some(name) = rest.strip_suffix(" off") {
                (name, Some(false))
            } else if let Some(name) = rest.strip_suffix(" on") {
                (name, Some(true))
            } else {
                (words.strip_prefix("toggle ")?, None)
            }
        };
    let name = name.strip_prefix("my ").or_else(|| name.strip_prefix("the ")).unwrap_or(name);
    (valid_name(name)
        && !matches!(name, "on" | "off")
        && !name.ends_with(" on")
        && !name.ends_with(" off")
        && !name.starts_with("off ")
        && !name.starts_with("on "))
    .then(|| Action::Toggle(name.into(), desired))
}

fn group_id(options: &Value, group: &str) -> Result<String> {
    let mut groups = options["groups"]
        .as_array()
        .ok_or("Cannot read group permissions.")?
        .iter()
        .filter(|g| discovery::plain(text(g, "name")) == group);
    let row = groups.next().ok_or("No exact group match.")?;
    if groups.next().is_some() {
        return Err("Several groups have that name.");
    }
    let id = text(row, "id");
    if !valid_id(id, "grp_")
        || !row["permissions"]
            .as_array()
            .is_some_and(|list| list.iter().any(|p| p == "*" || p == "group-instance-plus-create"))
    {
        return Err("Group plus creation is unavailable.");
    }
    Ok(id.into())
}

use discovery::text;

pub(super) async fn home(c: &Config, ctx: &Context, group: Option<String>) -> Result<String> {
    let bytes = request(&c.server_address, "1/accounts", Auth::Server(&c.bearer_token), None, 1024 * 1024)
        .await
        .map_err(|_| "Cannot read the home world.")?;
    let rows: Value = serde_json::from_slice(&bytes).map_err(|_| "Invalid accounts.")?;
    let me = rows
        .as_array()
        .and_then(|rows| rows.iter().find(|row| row["userId"] == ctx.account_id))
        .ok_or("Account unavailable.")?;
    let world = text(me, "homeLocation").split(':').next().unwrap_or_default();
    if !valid_id(world, "wrld_") {
        return Err("No home world found.");
    }
    let access = if let Some(name) = group {
        let options = discovery::get(c, ctx, "instances/options").await?;
        Access::GroupPlus(group_id(&options, &name)?)
    } else {
        Access::InvitePlus
    };
    open(c, ctx, world, access).await
}

#[derive(Debug, PartialEq)]
pub(super) enum Access {
    Invite,
    InvitePlus,
    GroupPlus(String),
}

impl Access {
    fn body(&self, world: &str) -> Value {
        let mut body = json!({"worldId":world,"type":"private","canRequestInvite":*self==Self::InvitePlus,"region":"eu","queueEnabled":false,"ageGate":false});
        if let Self::GroupPlus(id) = self {
            body["type"] = json!("group");
            body["groupId"] = json!(id);
            body["groupAccessType"] = json!("plus");
        }
        body
    }

    pub(super) fn url(&self, row: &Value, world: &str, account: &str) -> Option<String> {
        let (id, instance) = text(row, "location").split_once(':')?;
        if id != world {
            return None;
        }
        let access = instance
            .split('~')
            .skip(1)
            .filter(|tag| {
                !tag.starts_with("region(") && !tag.starts_with("nonce(") && !tag.starts_with("instanceName(")
            })
            .collect::<Vec<_>>();
        let owner = format!("private({account})");
        let valid = match self {
            Self::Invite => access == [owner.as_str()],
            Self::InvitePlus => {
                access.len() == 2 && access.contains(&owner.as_str()) && access.contains(&"canRequestInvite")
            }
            Self::GroupPlus(group) => {
                access.len() == 2
                    && access.contains(&format!("group({group})").as_str())
                    && access.contains(&"groupAccessType(plus)")
            }
        };
        if !valid {
            return None;
        }
        discovery::destination(row)
    }
}

pub(super) async fn open(c: &Config, ctx: &Context, world: &str, access: Access) -> Result<String> {
    if !valid_id(world, "wrld_") || game::running_game_processes() != 1 || context(c).await? != *ctx {
        return Err("Game or world changed.");
    }
    // A timeout may mean the instance already exists. Never retry the POST automatically.
    let bytes = request(
        &c.server_address,
        &format!("1/accounts/{}/instances", ctx.account_id),
        Auth::Server(&c.bearer_token),
        Some(&access.body(world).to_string()),
        65536,
    )
    .await
    .map_err(|_| "Creation uncertain. Check your instances before trying again.")?;
    let row: Value = serde_json::from_slice(&bytes).map_err(|_| "Invalid instance response.")?;
    let url = access.url(&row, world, &ctx.account_id).ok_or("Could not verify instance access.")?;
    if context(c).await? != *ctx || game::running_game_processes() != 1 || !game::open_in_running_game(&url).await {
        return Err("Instance created. Could not open its page.");
    }
    Ok("Opening the instance page.".into())
}

use crate::game;

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn natural_controls_preserve_drafts_and_never_round_bad_levels() {
        for (phrase, expected) in [
            ("Hey Claude, type Hi in there into my chat box.", "Hi in there"),
            ("Type Hello there in my text box please.", "Hello there"),
            ("Could you write Hi, Bob! into the chatbox?", "Hi, Bob!"),
        ] {
            assert_eq!(
                parse(&discovery::plain(phrase), phrase),
                Some(Action::Control(osc::Control::Draft(expected.into())))
            );
        }
        for phrase in ["toggle my jacket off", "turn the jacket off", "toggle off jacket"] {
            assert_eq!(parse(phrase, phrase), Some(Action::Toggle("jacket".into(), Some(false))));
        }
        for phrase in ["set glow to 50 percent", "Glow to 50%."] {
            assert_eq!(parse(&discovery::plain(phrase), phrase), Some(Action::Level("glow".into(), 50)));
        }
        for phrase in [
            "set glow to 101%",
            "set glow to -5%",
            "set glow to 1.5%",
            "toggle on jacket off",
            "do not type hi in my text box",
            "turn jacket off and launch vrchat",
        ] {
            assert_eq!(parse(&discovery::plain(phrase), phrase), None);
        }
    }

    #[test]
    fn commands_are_whole_and_bounded() {
        assert_eq!(
            parse("open an invite to my homeworld", "Open an invite+ to my homeworld"),
            Some(Action::Home(None))
        );
        for s in [
            "do not take a photo",
            "take a photo and close the game",
            "set eye height to 501 cm",
            "toggle off on shirt",
            "open group plus at home",
        ] {
            assert_eq!(parse(s, s), None);
        }
        assert_eq!(parse("toggle my shirt", "Toggle my shirt."), Some(Action::Toggle("shirt".into(), None)));
        assert_eq!(parse("toggle off shirt", "toggle off shirt"), Some(Action::Toggle("shirt".into(), Some(false))));
        assert_eq!(parse("turn on my jacket", "turn on my jacket"), Some(Action::Toggle("jacket".into(), Some(true))));
        assert_eq!(
            parse("draft chatbox hi", "Draft chatbox Hi!"),
            Some(Action::Control(osc::Control::Draft("Hi!".into())))
        );
        assert_eq!(
            parse("set eye height to 150 centimeters", "set eye height to 150 centimeters"),
            Some(Action::Control(osc::Control::Height(150)))
        );
        assert_eq!(parse("open invite plus at home", "open invite plus at home"), Some(Action::Home(None)));
    }

    #[test]
    fn instance_menu_checks_group_permission_and_returned_access() {
        let group = "grp_00000000-0000-0000-0000-000000000003";
        let world = "wrld_00000000-0000-0000-0000-000000000002";
        let user = "usr_00000000-0000-0000-0000-000000000001";
        let g = json!({"name":"Test","id":group,"permissions":["group-instance-plus-create"]});
        assert_eq!(group_id(&json!({"groups":[g]}), "test").unwrap(), group);
        assert!(group_id(&json!({"groups":[g,g]}), "test").is_err());
        assert!(group_id(&json!({"groups":[{"name":"Test","id":group,"permissions":[]}]}), "test").is_err());
        let plus = json!({"location":format!("{world}:1~private({user})~canRequestInvite~region(eu)")});
        assert!(Access::InvitePlus.url(&plus, world, user).is_some());
        assert!(Access::Invite.url(&plus, world, user).is_none());
        let access = Access::GroupPlus(group.into());
        assert_eq!(access.body(world)["groupAccessType"], "plus");
        let row = json!({"location":format!("{world}:1~group({group})~groupAccessType(plus)~region(eu)")});
        assert!(access.url(&row, world, user).is_some());
        assert!(Access::InvitePlus.url(&row, world, user).is_none());
        assert!(
            access
                .url(&json!({"location":format!("{world}:1~group({group})~groupAccessType(public)")}), world, user)
                .is_none()
        );
    }
}
