//! Speech can choose a topic. Only a subsequent selection can run an offered action.
use super::*;
use chrono::{Local, Timelike};

#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
pub(in crate::voice::commands) enum Intent {
    Cozy,
    Sleep,
    Different,
    Quiet,
    Social,
    Explore,
    Where,
    Yesterday,
}
use Intent::*;

const TOPICS: &[(Intent, &str, &[&str])] = &[
    (Yesterday, "recap yesterday in VRChat", &["yesterday", "last night"]),
    (
        Where,
        "tell me where my friends are",
        &[
            "wheres everyone",
            "where is everyone",
            "where are my friends",
            "where is everybody",
            "where are people",
            "whos around",
        ],
    ),
    (
        Quiet,
        "give me some peace and quiet",
        &["peace", "alone", "quiet", "overwhelmed", "antisocial", "privacy", "decompress", "solitude"],
    ),
    (
        Sleep,
        "help me wind down for bed",
        &[
            "getting late",
            "bedtime",
            "bed",
            "sleep",
            "sleepy",
            "sleeping",
            "tired",
            "wind down",
            "pajamas",
            "nighttime",
        ],
    ),
    (
        Different,
        "suggest an avatar I rarely wear",
        &["different", "rarely wear", "surprise me", "new look", "change things up", "mix it up"],
    ),
    (
        Cozy,
        "help me get comfortable",
        &["comfy", "comfortable", "cozy", "cosy", "relax", "relaxing", "chill", "cuddle", "snuggle", "soft", "hoodie"],
    ),
    (
        Social,
        "find friends I could join",
        &["social", "lonely", "company", "hang out", "make friends", "see people", "party"],
    ),
    (
        Explore,
        "find something fun to do",
        &["bored", "boring", "explore", "adventure", "something fun", "something to do", "new world", "fun"],
    ),
];

pub(super) fn classify(words: &str) -> Option<Intent> {
    let phrase = format!(" {words} ");
    TOPICS.iter().find(|(_, _, terms)| terms.iter().any(|t| phrase.contains(&format!(" {t} ")))).map(|t| t.0)
}

/// What the worker is offered for a sentence `classify` does not know.
pub(super) fn labels() -> Vec<(String, Intent)> {
    TOPICS.iter().map(|(intent, label, _)| ((*label).to_owned(), *intent)).collect()
}

pub(in crate::voice::commands) type Memory = BTreeMap<Intent, BTreeMap<String, u32>>;
fn file(ctx: &Context) -> std::path::PathBuf {
    platform::data_dir().join(format!("voice-preferences-{}.json", ctx.account_id))
}
fn memory(ctx: &Context) -> Memory {
    crate::config::load_json(&file(ctx)).unwrap_or_default()
}
pub(super) fn forget(ctx: &Context) -> Result<()> {
    crate::config::save_json_atomic(&file(ctx), &Memory::new()).map_err(|_| "Could not clear preferences.")
}
fn key(a: &Action) -> Option<String> {
    match a {
        Action::Wear(id) => Some(id.clone()),
        Action::Load(name) => Some(format!("preset:{name}")),
        _ => None,
    }
}
async fn remember(
    remote: &mut Option<remote::Remote>,
    c: &Config,
    ctx: &Context,
    intent: Intent,
    a: &Action,
    explicit: bool,
) -> Result<()> {
    let Some(id) = key(a) else { return Ok(()) };
    let mut prefs = remote.as_ref().map_or_else(|| memory(ctx), |r| r.preferences.clone());
    let scores = prefs.entry(intent).or_default();
    let best = scores.values().max().copied().unwrap_or_default();
    let count = scores.entry(id).or_default();
    *count = if explicit { best } else { *count }.saturating_add(1);
    if let Some(r) = remote {
        r.preferences = prefs;
        return r.save(c, &ctx.account_id).await;
    }
    crate::config::save_json_atomic(&file(ctx), &prefs).map_err(|_| "Could not save voice preferences.")
}

fn rows(v: &Value) -> impl Iterator<Item = &Value> {
    v.as_array().into_iter().flatten()
}
fn worlds(favorites: &Value, history: &Value) -> BTreeMap<String, String> {
    let mut names = BTreeMap::new();
    for (list, id, label) in [(history, "worldId", "worldName"), (&favorites["favorites"], "targetId", "targetName")] {
        for row in rows(list) {
            let (id, name) = (text(row, id), text(row, label));
            if valid_id(id, "wrld_") && valid_name(name) && row["missing"] != true {
                names.insert(id.to_owned(), name.to_owned());
            }
        }
    }
    names
}
fn yesterday(v: &Value, field: &str) -> bool {
    chrono::DateTime::parse_from_rfc3339(text(v, field))
        .is_ok_and(|dt| Some(dt.with_timezone(&Local).date_naive()) == Local::now().date_naive().pred_opt())
}
fn recap(places: &Value, people: &Value, avatars: &Value) -> String {
    let mut parts = vec![];
    for (label, list, field, date) in [
        ("Visited", places, "worldName", "createdAt"),
        ("Friends seen", people, "displayName", "createdAt"),
        ("Avatars last worn", avatars, "name", "lastUsedAt"),
    ] {
        let mut seen = HashSet::new();
        let names = rows(list)
            .filter(|r| yesterday(r, date) && (field != "displayName" || r["isFriend"] == true))
            .map(|r| text(r, field))
            .filter(|s| valid_name(s) && seen.insert(*s))
            .take(3)
            .collect::<Vec<_>>();
        if !names.is_empty() {
            parts.push(format!("{label}: {}", names.join(", ")))
        }
    }
    if parts.is_empty() { "I found no entries for yesterday in recent history.".into() } else { parts.join(". ") }
}

fn social(people: &Value, worlds: &BTreeMap<String, String>) -> (String, Vec<Entry>) {
    let mut groups = BTreeMap::<&str, Vec<&str>>::new();
    for f in rows(people).filter(|f| destination(f).is_some() && valid_name(text(f, "displayName"))) {
        groups.entry(text(f, "location")).or_default().push(text(f, "displayName"));
    }
    let mut places = groups.into_iter().collect::<Vec<_>>();
    places.sort_by_key(|(_, names)| std::cmp::Reverse(names.len()));
    let mut list = friends(people);
    let mut order = BTreeMap::new();
    let mut summary = vec![];
    for (loc, names) in places.iter().take(3) {
        let world = worlds.get(loc.split(':').next().unwrap_or_default()).map_or("an instance", String::as_str);
        for n in names {
            order.insert(*n, summary.len());
        }
        let extra = if names.len() > 1 { format!(" and {} more", names.len() - 1) } else { String::new() };
        summary.push(format!("{}{extra} in {world}", names[0]));
    }
    list.sort_by_key(|e| order.get(e.name.as_str()).copied().unwrap_or(usize::MAX));
    for e in &mut list {
        e.name = format!("join {}", e.name);
    }
    (if summary.is_empty() { "No friends with visible destinations.".into() } else { summary.join(". ") }, list)
}

fn rank(name: &str, intent: Intent) -> bool {
    let s = plain(name);
    TOPICS.iter().any(|(topic, _, terms)| {
        (*topic == intent || matches!(intent, Sleep | Quiet) && *topic == Cozy) && terms.iter().any(|t| s.contains(t))
    })
}

impl Dialogue {
    pub(in crate::voice::commands) async fn learn(&mut self, c: &Config, ctx: &Context, a: &Action) {
        if let Some(intent) = self.learning.take()
            && remember(&mut self.remote, c, ctx, intent, a, false).await.is_err()
        {
            tracing::warn!("Voice preference could not be saved");
        }
    }
    pub(super) async fn suggest(
        &mut self,
        o: &Options,
        c: &Config,
        ctx: &Context,
        intent: Intent,
        words: &str,
        choices: &[(String, Action)],
    ) -> Result<Reply> {
        let explicit = words.starts_with("remember ");
        if explicit {
            if !matches!(intent, Sleep | Cozy | Different | Quiet) {
                return Err("Which avatar preference should I remember?");
            }
            let id = ctx.avatar_id.as_ref().filter(|id| ctx.allows(id)).ok_or("No eligible current avatar.")?;
            remember(&mut self.remote, c, ctx, intent, &Action::Wear(id.clone()), true).await?;
            return Ok(Reply::Message("I'll suggest this avatar first next time.".into()));
        }
        if intent == Yesterday {
            let (places, people, avatars) = tokio::try_join!(
                get(c, ctx, "game-log?types=Location&limit=500"),
                get(c, ctx, "game-log?types=OnPlayerJoined&limit=1000"),
                get(c, ctx, "avatar-history")
            )?;
            return Ok(Reply::Message(recap(&places, &people, &avatars)));
        }
        let mut options = vec![];
        if matches!(intent, Sleep | Cozy | Different | Quiet) {
            let mut avatars = self.catalogue(c, ctx, Kind::Avatar).await.unwrap_or_default();
            let mut recent = HashSet::new();
            if intent == Different {
                let history = get(c, ctx, "avatar-history").await?;
                recent.extend(rows(&history).map(|r| text(r, "id").to_owned()));
            }
            avatars
                .retain(|e| matches!(&e.action,Action::Wear(id) if ctx.allows(id)&&ctx.avatar_id.as_ref()!=Some(id)));
            let mut seen = HashSet::new();
            for (_, action) in choices {
                if let Action::Load(name) = action
                    && seen.insert(name)
                {
                    avatars.push(Entry {
                        name: format!("outfit {name}"),
                        detail: String::new(),
                        action: action.clone(),
                    });
                }
            }
            let prefs = self.remote.as_ref().map_or_else(|| memory(ctx), |r| r.preferences.clone());
            let scores = prefs.get(&intent);
            avatars.sort_by_key(|e| {
                let id = key(&e.action).unwrap_or_default();
                let votes = scores.and_then(|s| s.get(&id)).copied().unwrap_or_default();
                (std::cmp::Reverse(votes), intent == Different && recent.contains(&id), !rank(&e.name, intent))
            });
            if intent == Quiet {
                options.push(Entry {
                    name: "turn on do not disturb".into(),
                    detail: String::new(),
                    action: Action::Server("dndOn"),
                });
            }
            for mut e in avatars.into_iter().take(if intent == Quiet { 1 } else { 2 }) {
                e.name = format!("wear {}", e.name);
                options.push(e);
            }
        }
        if intent != Different {
            let (fav, history) =
                tokio::join!(get(c, ctx, "favorites?type=world"), get(c, ctx, "game-log?types=Location&limit=100"));
            let history = history.unwrap_or_default();
            let names = worlds(&fav.unwrap_or_default(), &history);
            if matches!(intent, Where | Social | Explore) {
                let (summary, people) = social(&get(c, ctx, "friends").await?, &names);
                if intent == Where {
                    return Ok(Reply::Message(summary));
                }
                options.extend(people.into_iter().take(if intent == Social { 3 } else { 1 }));
            }
            let late = matches!(Local::now().hour(),0..=5|22..=23);
            let mut places = names.into_iter().collect::<Vec<_>>();
            places.sort_by_key(|(id, name)| {
                (
                    !rank(name, intent),
                    !rank(name, if late { Sleep } else { Cozy }),
                    rows(&history).any(|r| text(r, "worldId") == id),
                )
            });
            for (id, name) in places.into_iter().take(3 - options.len()) {
                options.push(Entry {
                    name: format!("open {name} invite only"),
                    detail: String::new(),
                    action: Action::PrivateWorld(id),
                });
            }
        }
        if options.is_empty() {
            return Err("No suitable options available.");
        }
        let prompt = if let [item] = options.as_slice() {
            format!("Would you like to {}?", item.name)
        } else {
            format!("Would you like to {}?", options.iter().map(|e| e.name.as_str()).collect::<Vec<_>>().join(" or "))
        };
        self.ask(o, Question::Suggestions(intent, options), prompt).await
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn moods_and_questions_do_not_require_exact_phrasing() {
        for (phrase, expected) in [
            ("I'm feeling comfy", Cozy),
            ("I could use some company", Social),
            ("I need peace", Quiet),
            ("It's getting late", Sleep),
            ("Something different today", Different),
            ("Where's everyone?", Where),
            ("What did we do yesterday?", Yesterday),
            ("I'm bored", Explore),
            ("Remember that I like this one for sleeping", Sleep),
        ] {
            assert_eq!(classify(&plain(phrase)), Some(expected));
        }
        assert_eq!(classify("partygoers"), None);
        assert!(check_in(&plain("Can you hear me?")));
    }

    #[test]
    fn one_question_cannot_authorize_another_action() {
        let options = Question::Suggestions(
            Sleep,
            vec![Entry { name: "sleep".into(), detail: String::new(), action: Action::Load("night".into()) }],
        );
        assert!(options.accepts("option one"));
        assert!(options.accepts("yes"));
        assert!(options.accepts("sleep"));
        for words in ["two", "close vrchat", "turn off do not disturb", "confirm close"] {
            assert!(!options.accepts(words));
        }
        assert!(Question::Close(123).accepts("confirm close"));
        assert!(!Question::Close(123).accepts("yes"));
        assert!(!Question::Forget.accepts("confirm close"));
    }

    #[test]
    fn private_destination_must_belong_to_the_requested_account_and_world() {
        let a = "usr_00000000-0000-0000-0000-000000000001";
        let w = "wrld_00000000-0000-0000-0000-000000000002";
        let row = json!({"location":format!("{w}:123~private({a})~region(eu)")});
        assert!(quick::Access::Invite.url(&row, w, a).is_some());
        assert!(quick::Access::Invite.url(&row, w, "usr_other").is_none());
        assert!(quick::Access::Invite.url(&row, "wrld_other", a).is_none());
        assert!(
            quick::Access::Invite
                .url(&json!({"location":format!("{w}:123~private({a})~canRequestInvite")}), w, a)
                .is_none()
        );
    }
    #[test]
    fn history_uses_local_dates_and_omits_strangers() {
        let day = Local::now()
            .date_naive()
            .pred_opt()
            .unwrap()
            .and_hms_opt(12, 0, 0)
            .unwrap()
            .and_local_timezone(Local)
            .unwrap()
            .to_rfc3339();
        let people = json!([{"createdAt":day,"displayName":"Example","isFriend":true},{"createdAt":day,"displayName":"Stranger","isFriend":false}]);
        assert_eq!(recap(&Value::Null, &people, &Value::Null), "Friends seen: Example");
    }
}
