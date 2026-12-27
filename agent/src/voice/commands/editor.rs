//! The live editor shares the voice session and undo stack. VRCX has no equivalent.
use super::*;

#[derive(Deserialize)]
pub(in crate::voice) struct Exchange {
    pub(in crate::voice) active: bool,
    command: Option<Preset>,
}

impl discovery::Dialogue {
    fn edits(&self) -> &[remote::ControlEdit] {
        self.remote.as_ref().and_then(|r| r.controls.as_deref()).unwrap_or_default()
    }

    pub(super) async fn controls(&self, avatar: &str) -> Result<Vec<osc::ControlInfo>> {
        let mut controls = osc::catalogue(avatar).await?;
        for control in &mut controls {
            if let Some(edit) = self.edits().iter().find(|e| e.avatar_id == avatar && e.key == control.key) {
                if control.kind == "bool" {
                    control.inverted = edit.inverted.unwrap_or(control.inverted);
                }
                control.aliases.splice(..0, edit.aliases.clone());
            }
            control.aliases.retain(|a| !a.is_empty() && a.encode_utf16().count() <= 64);
            control.aliases.truncate(32);
        }
        Ok(controls)
    }

    pub(super) async fn local_command(
        &self,
        pcm: &[u8],
        ctx: &Context,
        phrases: &[(String, Action)],
    ) -> Option<String> {
        let avatar = ctx.avatar_id.as_deref()?;
        let mut grammar = vec!["undo that".to_owned()];
        for (name, action) in phrases {
            if matches!(action, Action::Load(_)) && name.starts_with("load ") {
                grammar.push(name.clone());
            }
        }
        for control in self.controls(avatar).await.ok()?.into_iter().filter(|c| c.kind == "bool") {
            for label in std::iter::once(control.label).chain(control.aliases.into_iter().take(2)) {
                let name = discovery::plain(&label);
                if name.is_empty() || name.len() > 64 {
                    continue;
                }
                grammar.extend([format!("toggle {name}"), format!("turn {name} on"), format!("turn {name} off")]);
            }
        }
        grammar.truncate(512);
        let heard = crate::voice::local::recognize(pcm, &grammar).await?;
        grammar.contains(&heard).then_some(heard)
    }
}

fn checked(
    avatar: &str,
    mut values: Values,
    controls: &[osc::ControlInfo],
    edits: &[remote::ControlEdit],
) -> Result<Values> {
    let invalid = "Check the current avatar controls.";
    if !valid_values(&values) {
        return Err(invalid);
    }
    let direct = values.clone();
    for (key, value) in &direct {
        let control = controls.iter().find(|c| c.key == *key).ok_or(invalid)?;
        match control.kind.as_str() {
            "bool" if value.is_boolean() => {
                for link in edits.iter().filter(|e| e.avatar_id == avatar && e.key == *key).flat_map(|e| &e.links) {
                    // Explicit preset values win. A removed link must not disable the source switch.
                    if direct.contains_key(link) || !controls.iter().any(|c| c.key == *link && c.kind == "bool") {
                        continue;
                    }
                    if values.insert(link.clone(), value.clone()).is_some_and(|old| old != *value) {
                        return Err("Linked switches disagree.");
                    }
                }
            }
            "int" if value.as_u64().is_some_and(|v| v <= 255) => {}
            "float" if value.as_f64().is_some_and(|v| (-1.0..=1.0).contains(&v)) => {
                values.insert(key.clone(), json!(value.as_f64().unwrap()));
            }
            _ => return Err(invalid),
        }
    }
    valid_values(&values).then_some(values).ok_or(invalid)
}

impl Session {
    pub(in crate::voice) fn record(&mut self, stage: &'static str, message: &'static str) {
        if self.diagnostics.len() >= 20 {
            self.diagnostics.remove(0);
        }
        self.diagnostics.push(json!({"at":chrono::Utc::now().to_rfc3339(),"stage":stage,"message":message}));
    }

    fn remember(&mut self, preset: Preset) {
        if let Some(Undo::Outfit(old)) = self.undo.take()
            && old.avatar_id == preset.avatar_id
        {
            if self.older.len() >= 19 {
                self.older.remove(0);
            }
            self.older.push(Undo::Outfit(old));
        } else {
            self.older.clear();
        }
        self.undo = Some(Undo::Outfit(preset));
    }

    pub(super) async fn tracked(&mut self, c: &Config, ctx: &Context, preset: Preset, remember: bool) -> Result<()> {
        still_worn(c, ctx, &preset).await?;
        let before = osc::apply_tracked(&preset.avatar_id, &preset.values)
            .await
            .map_err(|_| "Could not verify the change. Check OSC.")?;
        if remember && !before.is_empty() && before != preset.values {
            self.remember(Preset { avatar_id: preset.avatar_id, values: before });
        }
        Ok(())
    }

    // Legacy name resolution can find a writable parameter deliberately hidden from the menu.
    pub(super) async fn direct(
        &mut self,
        c: &Config,
        ctx: &Context,
        avatar: String,
        key: String,
        value: Value,
    ) -> Result<()> {
        let linked = self.dialogue.edits().iter().any(|e| e.avatar_id == avatar && e.key == key && !e.links.is_empty());
        let values = Values::from([(key, value)]);
        if linked {
            self.change(c, ctx, avatar, values).await
        } else {
            self.tracked(c, ctx, Preset { avatar_id: avatar, values }, true).await
        }
    }

    pub(super) async fn change(&mut self, c: &Config, ctx: &Context, avatar: String, values: Values) -> Result<()> {
        if ctx.restricted || ctx.avatar_id.as_ref() != Some(&avatar) {
            return Err("Check the avatar and safety mode.");
        }
        let controls = self.dialogue.controls(&avatar).await?;
        let values = checked(&avatar, values, &controls, self.dialogue.edits())?;
        self.tracked(c, ctx, Preset { avatar_id: avatar, values }, true).await
    }

    pub(in crate::voice) async fn report(&mut self, o: &Options, c: &Config) -> Result<(Context, Exchange)> {
        let ctx = context(c).await?;
        if ctx.restricted || !o.accounts.contains_key(&ctx.account_id) {
            return Err("Editor unavailable.");
        }
        let avatar = ctx.avatar_id.as_deref().ok_or("No avatar loaded.")?;
        self.bind(&ctx);
        if self.dialogue.remote.is_none() {
            self.bind_profile(Some(remote::Remote::get(c, &ctx.account_id).await?));
        }
        let controls = self.dialogue.controls(avatar).await?;
        let body = json!({"accountId":ctx.account_id,"session":ctx.session,"avatarId":avatar,
            "controls":controls,"diagnostics":self.diagnostics})
        .to_string();
        if body.len() > 1048576 {
            return Err("Avatar too large.");
        }
        let bytes =
            request(&c.server_address, &route(c, "controls")?, Auth::Server(&c.bearer_token), Some(&body), 65536)
                .await
                .map_err(|_| "Control editor unavailable.")?;
        let exchange: Exchange = serde_json::from_slice(&bytes).map_err(|_| "Invalid control response.")?;
        Ok((ctx, exchange))
    }

    pub(in crate::voice) async fn accept(&mut self, c: &Config, ctx: Context, exchange: Exchange) -> Result<()> {
        if let Some(command) = exchange.command {
            self.bind_profile(Some(remote::Remote::get(c, &ctx.account_id).await?));
            self.cancel_pending();
            let result = self.change(c, &ctx, command.avatar_id, command.values).await;
            self.record("editor", if result.is_ok() { "Change verified" } else { "Change failed" });
            result?;
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exchange_accepts_idle_and_active_responses() {
        let idle: Exchange = serde_json::from_value(json!({"active":false})).unwrap();
        assert!(!idle.active && idle.command.is_none());
        let active: Exchange =
            serde_json::from_value(json!({"active":true,"command":{"avatarId":"one","values":{"hat":false}}})).unwrap();
        assert_eq!(active.command.unwrap().values["hat"], json!(false));
    }

    #[test]
    fn links_apply_once_and_only_on_their_avatar() {
        let controls = ["a", "b", "c"].map(|key| osc::ControlInfo {
            key: key.into(),
            label: key.into(),
            menu: String::new(),
            kind: "bool".into(),
            aliases: vec![],
            value: json!(false),
            inverted: false,
        });
        let edits = [("a", "b"), ("b", "c")].map(|(key, link)| remote::ControlEdit {
            avatar_id: "one".into(),
            key: key.into(),
            aliases: vec![],
            inverted: None,
            links: vec![link.into()],
        });
        let values = Values::from([("a".into(), json!(true))]);
        assert_eq!(checked("one", values.clone(), &controls, &edits).unwrap().len(), 2);
        assert_eq!(checked("two", values.clone(), &controls, &edits).unwrap(), values);
        assert_eq!(checked("one", values.clone(), &controls[..1], &edits).unwrap(), values);
        let preset = Values::from([("a".into(), json!(true)), ("b".into(), json!(false))]);
        let applied = checked("one", preset, &controls, &edits).unwrap();
        assert_eq!(applied["a"], json!(true));
        assert_eq!(applied["b"], json!(false));
        assert_eq!(applied["c"], json!(false));
        assert!(checked("one", Values::from([("a".into(), json!(1))]), &controls, &edits).is_err());
    }

    #[test]
    fn history_is_bounded_and_does_not_cross_avatars() {
        let mut s = Session::default();
        for _ in 0..30 {
            s.remember(Preset { avatar_id: "one".into(), values: Values::new() });
        }
        assert_eq!(s.older.len(), 19);
        s.remember(Preset { avatar_id: "two".into(), values: Values::new() });
        assert!(s.older.is_empty());
    }
}
