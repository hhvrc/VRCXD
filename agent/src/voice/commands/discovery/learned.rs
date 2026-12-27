//! Remember only a confirmed choice that the desktop successfully executed.
//! A stored phrase can narrow a fresh lookup, never supply a game command.
use super::*;
use remote::Match;

impl Match {
    fn same_scope(&self, phrase: &str, avatar: Option<&str>) -> bool {
        self.phrase == phrase && self.parameter.as_ref().map(|_| self.avatar_id.as_str()) == avatar
    }

    fn record(self, rows: &mut Vec<Self>) {
        let scope = self.parameter.as_ref().map(|_| self.avatar_id.as_str());
        let mut count = self.confirmations;
        rows.retain(|old| {
            if !old.same_scope(&self.phrase, scope) {
                return true;
            }
            if old.avatar_id == self.avatar_id && old.parameter == self.parameter {
                count = 2;
            }
            false
        });
        if rows.len() < 256 {
            rows.push(Self { confirmations: count, ..self });
        }
    }
}

impl Dialogue {
    pub(super) fn remembered(&self, phrase: &str, avatar: Option<&str>) -> Option<&Match> {
        self.remote.as_ref()?.matches.as_ref()?.iter().find(|m| m.same_scope(phrase, avatar))
    }

    pub(super) fn confirmed(&mut self, phrase: &str, avatar: &str, parameter: Option<String>, reply: &str) {
        if !valid_name(phrase)
            || phrase.encode_utf16().count() > 64
            || self.remote.as_ref().and_then(|r| r.matches.as_ref()).is_none()
        {
            return;
        }
        self.correction = Some(Match {
            phrase: phrase.into(),
            avatar_id: avatar.into(),
            parameter,
            confirmations: if assurance(reply) { 2 } else { 1 },
        });
    }

    pub(in crate::voice::commands) async fn save_correction(&mut self, c: &Config, ctx: &Context) {
        let Some(item) = self.correction.take() else { return };
        let Some(mut next) = self.remote.clone() else { return };
        let Some(rows) = &mut next.matches else { return };
        item.clone().record(rows);
        if Some(&next) == self.remote.as_ref() {
            return;
        }
        if next.save(c, &ctx.account_id).await.is_ok() {
            self.last_match = Some(item);
            self.remote = Some(next);
        } else {
            tracing::warn!("Could not save confirmed voice match");
        }
    }

    pub(super) async fn forget_match(&mut self, c: &Config, ctx: &Context, words: &str) -> Result<Reply> {
        let missing = "I couldn't find a learned match for that.";
        let mut next = self.remote.clone().ok_or(missing)?;
        let rows = next.matches.as_mut().ok_or(missing)?;
        let index = rows
            .iter()
            .position(|m| {
                if let Some(name) = words.strip_prefix("forget avatar ") {
                    m.same_scope(name, None)
                } else if let Some(name) = words.strip_prefix("forget toggle ") {
                    m.parameter.is_some() && m.same_scope(name, ctx.avatar_id.as_deref())
                } else {
                    self.last_match.as_ref().is_some_and(|last| {
                        last.phrase == m.phrase && last.avatar_id == m.avatar_id && last.parameter == m.parameter
                    })
                }
            })
            .ok_or(missing)?;
        rows.remove(index);
        next.save(c, &ctx.account_id).await?;
        self.remote = Some(next);
        self.last_match = None;
        Ok(Reply::Message("Forgot that match.".into()))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn confirmations_build_confidence_but_corrections_start_over() {
        let mut d = Dialogue { remote: Some(remote::Remote::default()), ..Default::default() };
        d.remote.as_mut().unwrap().matches = Some(vec![]);
        d.confirmed("solar", "first", None, "yes");
        let first = d.correction.take().unwrap();
        let rows = d.remote.as_mut().unwrap().matches.as_mut().unwrap();
        first.clone().record(rows);
        assert_eq!(rows[0].confirmations, 1);
        first.clone().record(rows);
        assert_eq!(rows[0].confirmations, 2);
        Match { avatar_id: "second".into(), ..first }.record(rows);
        assert_eq!(rows.len(), 1);
        assert_eq!(rows[0].confirmations, 1);
        d.confirmed("solar", "first", Some("VF1_Solar".into()), "yeah thats the one");
        d.correction.take().unwrap().record(d.remote.as_mut().unwrap().matches.as_mut().unwrap());
        assert_eq!(d.remembered("solar", Some("first")).unwrap().confirmations, 2);
        assert!(d.remembered("solar", Some("second")).is_none());
        assert_eq!(d.remembered("solar", None).unwrap().avatar_id, "second");
    }
}
