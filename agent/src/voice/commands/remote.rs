//! Only portable vocabulary crosses the account boundary. A stale edit must never be retried blind.
use super::*;
use discovery::suggestions::Memory;

#[derive(Clone, Default, PartialEq, Debug)]
pub(in crate::voice) struct Remote {
    revision: u32,
    pub(super) controls: Option<Vec<ControlEdit>>,
    pub(super) matches: Option<Vec<Match>>,
    pub(in crate::voice) profile: Profile,
    pub(super) preferences: Memory,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Match {
    pub(super) phrase: String,
    pub(super) avatar_id: String,
    pub(super) parameter: Option<String>,
    pub(super) confirmations: u8,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct ControlEdit {
    pub(super) avatar_id: String,
    pub(super) key: String,
    pub(super) aliases: Vec<String>,
    pub(super) inverted: Option<bool>,
    pub(super) links: Vec<String>,
}

impl Remote {
    fn decode(bytes: &[u8]) -> Result<Self> {
        let invalid = "Invalid VRCXD voice profile.";
        let mut v: Value = serde_json::from_slice(bytes).map_err(|_| invalid)?;
        let fields = v.as_object_mut().ok_or(invalid)?;
        let revision = serde_json::from_value(fields.remove("revision").ok_or(invalid)?).map_err(|_| invalid)?;
        let preferences = serde_json::from_value(fields.remove("preferences").ok_or(invalid)?).map_err(|_| invalid)?;
        let controls = fields.remove("controls").map(serde_json::from_value).transpose().map_err(|_| invalid)?;
        let matches = fields.remove("matches").map(serde_json::from_value).transpose().map_err(|_| invalid)?;
        let profile: Profile = serde_json::from_value(v).map_err(|_| invalid)?;
        profile.validate()?;
        Ok(Self { revision, preferences, profile, matches, controls })
    }
    fn encode(&self) -> String {
        let mut v = json!(self.profile);
        v["revision"] = json!(self.revision);
        v["preferences"] = json!(self.preferences);
        if let Some(matches) = &self.matches {
            v["matches"] = json!(matches);
        }
        if let Some(controls) = &self.controls {
            v["controls"] = json!(controls);
        }
        v.to_string()
    }
    async fn exchange(c: &Config, id: &str, body: Option<&str>) -> Result<Self> {
        if !valid_id(id, "usr_") {
            return Err("Invalid voice account.");
        }
        let mut path = format!("1/accounts/{id}/voice-profile");
        if body.is_none() {
            path.push_str("?includeMatches=true&includeControls=true");
        }
        let bytes = request(&c.server_address, &path, Auth::Server(&c.bearer_token), body, 524288)
            .await
            .map_err(|_| "Voice profile unavailable or changed. Reopen settings and try again.")?;
        Self::decode(&bytes)
    }
    pub(in crate::voice) async fn get(c: &Config, id: &str) -> Result<Self> {
        Self::exchange(c, id, None).await
    }
    pub(in crate::voice) async fn save(&mut self, c: &Config, id: &str) -> Result<()> {
        self.profile.validate()?;
        let saved = Self::exchange(c, id, Some(&self.encode())).await?;
        if saved.revision != self.revision + 1
            || self.profile != saved.profile
            || self.preferences != saved.preferences
            || self.matches != saved.matches
            || self.controls != saved.controls
        {
            return Err("Check the saved voice profile in VRCXD.");
        }
        *self = saved;
        Ok(())
    }
    fn edit(&mut self, profile: &Profile, loaded: bool) -> Result<bool> {
        if !loaded && self.revision > 0 {
            if profile == &Profile::default() || profile == &self.profile {
                return Ok(false);
            }
            return Err("VRCXD already has shortcuts. Connect with an empty profile first.");
        }
        for (alias, target) in &self.profile.phrases {
            if profile.phrases.get(alias) == Some(target)
                && self.profile.teachable().iter().find(|(t, _)| t == target)
                    != profile.teachable().iter().find(|(t, _)| t == target)
            {
                return Err("Remove affected phrases before assigning an alias to a different avatar.");
            }
        }
        if self.profile == *profile {
            return Ok(false);
        }
        self.profile = profile.clone();
        Ok(true)
    }
}

pub(in crate::voice) type Profiles = BTreeMap<String, Remote>;
pub(in crate::voice) async fn store(c: &Config, o: &mut Options, loaded: &mut Profiles) -> Result<()> {
    if loaded.is_empty() {
        let training = crate::voice::training::Training::read(&crate::voice::training::file())?;
        let calibration = std::mem::take(&mut o.capture);
        training.apply(o);
        o.capture = calibration;
    }
    for (id, profile) in &mut o.accounts {
        let mut snapshot = match loaded.get(id) {
            Some(v) => v.clone(),
            None => Remote::get(c, id).await?,
        };
        let migrate = snapshot.revision == 0 && !loaded.contains_key(id);
        if migrate {
            let mut outfits = stored(id)?;
            for (name, preset) in &mut profile.presets {
                if let Some(saved) = outfits.remove(name) {
                    if preset.avatar_id != saved.avatar_id || !preset.values.keys().eq(saved.values.keys()) {
                        return Err("Check saved outfits before importing.");
                    }
                    *preset = saved;
                }
            }
            let path = platform::data_dir().join(format!("voice-preferences-{id}.json"));
            if path.exists() {
                snapshot.preferences = config::load_json(&path).ok_or("Check saved voice preferences.")?;
            }
        }
        if snapshot.edit(profile, loaded.contains_key(id))? || migrate && !snapshot.preferences.is_empty() {
            snapshot.save(c, id).await?;
        }
        loaded.insert(id.clone(), snapshot);
        *profile = Profile::default();
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn profile_cannot_set_device_permissions() {
        for key in [
            "enabled",
            "token",
            "gameControl",
            "capture",
            "quickControls",
            "continueListening",
            "shareAvatar",
            "localCommands",
            "liveEditor",
        ] {
            let mut v: Value = serde_json::from_str(&Remote::default().encode()).unwrap();
            v[key] = json!(true);
            assert!(Remote::decode(v.to_string().as_bytes()).is_err());
        }
    }
    #[test]
    fn reinstall_keeps_existing_commands_until_explicitly_edited() {
        let mut r = Remote { revision: 3, ..Default::default() };
        r.controls = Some(vec![ControlEdit {
            avatar_id: "avtr_00000000-0000-0000-0000-000000000001".into(),
            key: "Coat".into(),
            aliases: vec!["jacket".into()],
            inverted: Some(true),
            links: vec!["Hood".into()],
        }]);
        r.profile.avatars.insert("Red".into(), "avtr_00000000-0000-0000-0000-000000000001".into());
        assert_eq!(Remote::decode(r.encode().as_bytes()).unwrap(), r);
        assert!(!r.edit(&Profile::default(), false).unwrap());
        assert_eq!(r.profile.avatars.len(), 1);
        let mut other = r.profile.clone();
        other.avatars.insert("Blue".into(), other.avatars["Red"].clone());
        assert!(r.edit(&other, false).is_err());
        assert!(r.edit(&Profile::default(), true).unwrap());
    }
}
