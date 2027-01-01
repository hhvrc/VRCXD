//! Resolve names against the active account. Only candidate phrases go to the worker.
//! A location is read again just before joining and never comes from inference.
mod controls;
mod learned;
pub(super) mod suggestions;

use super::{
    guard::{Phrase, Refusal},
    *,
};
use crate::{
    game,
    voice::{
        training,
        turn::{self, Turn},
    },
};

#[derive(Clone, Copy, Debug, PartialEq)]
enum Kind {
    Avatar,
    Friend,
}

#[derive(Clone)]
struct Entry {
    name: String,
    detail: String,
    action: Action,
}

enum Question {
    Toggle(String, String, String, Option<bool>),
    /// Menu controls that were not certain. A yes, or the name of one's menu, changes one of them.
    Control {
        avatar: String,
        options: Vec<controls::Found>,
        learn: bool,
    },
    Close(u32),
    Forget,
    Suggestions(suggestions::Intent, Vec<Entry>),
    Names(Kind, String, Vec<Entry>),
    /// A command the model picked. Only a yes runs it.
    Guess(Action),
}

/// What the worker may choose between for a sentence that is no configured phrase.
#[derive(Clone)]
enum Meaning {
    Act(Action),
    Topic(suggestions::Intent),
}

struct Utterance<'a> {
    pcm: &'a [u8],
    words: &'a str,
    original: &'a str,
    choices: &'a [(String, Action)],
    /// Whether what is no command may be answered.
    talk: bool,
}

fn assurance(words: &str) -> bool {
    let reply = words.strip_prefix("yeah ").or_else(|| words.strip_prefix("yes ")).unwrap_or(words);
    matches!(reply, "thats the one" | "that is the one" | "remember that" | "always use that one" | "thats right")
}

fn agreed(words: &str) -> bool {
    assurance(words) || matches!(words, "yes" | "yeah" | "yep" | "yes do it" | "do it" | "confirm" | "ja")
}

/// Ends a question of the agent's own. Without one only the first few mean anything.
fn dismissed(words: &str, asked: bool) -> bool {
    matches!(words, "cancel" | "never mind" | "nevermind" | "avbryt")
        || asked && matches!(words, "no" | "nope" | "none" | "neither" | "stop" | "forget it" | "nei")
}

const UNAVAILABLE: &str = "That command is unavailable right now.";
/// Whether an action, also one offered earlier, may run in the room and on the avatar of now.
fn available(ctx: &Context, choices: &[(String, Action)], action: &Action) -> bool {
    match action {
        Action::Wear(id) => ctx.allows(id),
        Action::Join(_) | Action::PrivateWorld(_) => true,
        _ => choices.iter().any(|(_, known)| known == action),
    }
}

impl Question {
    fn accepts(&self, words: &str) -> bool {
        match self {
            Self::Toggle(..) => agreed(words),
            Self::Control { options, .. } => controls::pick(options, words).is_some(),
            Self::Close(_) => words == "confirm close",
            Self::Forget => words == "confirm forget",
            Self::Guess(_) => agreed(words),
            Self::Suggestions(_, items) => choice(items, words).is_some(),
            Self::Names(_, _, items) => {
                number(words).is_some_and(|i| i < items.len())
                    || (query(words).is_none()
                        && !words.starts_with("remember ")
                        && !close_request(words)
                        && !launch_request(words))
            }
        }
    }
}

#[derive(Default)]
pub(super) struct Dialogue {
    pub(super) remote: Option<remote::Remote>,
    question: Option<(Instant, Question)>,
    /// How often this request has asked for its name again. See `ask_name`.
    retries: u8,
    followup: bool,
    answered: bool,
    ticket: Option<String>,
    learning: Option<suggestions::Intent>,
    correction: Option<remote::Match>,
    last_match: Option<remote::Match>,
    /// The speech that came with the answer being returned.
    audio: Option<Vec<u8>>,
    avatars: Option<(Instant, Vec<Entry>)>,
    /// The control “it” means: when it was changed, on which avatar, and what was said.
    last_control: Option<(Instant, String, controls::Found)>,
    /// The avatar last seen worn, and the one before it.
    worn: Option<String>,
    previous: Option<String>,
    #[cfg(test)]
    fake_controls: Option<Vec<osc::ControlInfo>>,
}

enum Heard {
    /// The normalized words, and the transcript as it was.
    Command(String, String),
    /// Already answered by the worker. Only ever shown and spoken, never read as a command.
    Answer(String),
}

pub(super) enum Reply {
    Run(Action),
    Message(String),
}

pub(super) fn plain(text: &str) -> String {
    let (words, _) = spoken(text);
    without_fillers(&words).join(" ").replace("vr chat", "vrchat")
}

fn launch_request(words: &str) -> bool {
    launch_mode(words).is_some()
}

#[derive(Debug, PartialEq)]
enum LaunchMode {
    Configured,
    Desktop,
}

fn launch_mode(words: &str) -> Option<LaunchMode> {
    let words = words.strip_prefix("claude ").unwrap_or(words);
    let words = ["can you ", "could you ", "would you "].iter().find_map(|p| words.strip_prefix(p)).unwrap_or(words);
    let words = words.strip_prefix("please ").unwrap_or(words);
    let desktop = [" in desktop mode", " in desktop", " on desktop", " in non vr mode", " without vr", " desktop mode"]
        .iter()
        .find_map(|suffix| words.strip_suffix(suffix));
    matches!(
        desktop.unwrap_or(words),
        "launch vrchat" | "start vrchat" | "open vrchat" | "launch the game" | "start the game" | "open the game"
    )
    .then_some(if desktop.is_some() { LaunchMode::Desktop } else { LaunchMode::Configured })
}

fn close_request(words: &str) -> bool {
    let words = words.strip_prefix("can you ").or_else(|| words.strip_prefix("could you ")).unwrap_or(words);
    matches!(
        words,
        "close vrchat" | "quit vrchat" | "exit vrchat" | "close the game" | "quit the game" | "exit the game"
    )
}

fn query(words: &str) -> Option<(Kind, &str)> {
    let words = words.strip_prefix("can you ").or_else(|| words.strip_prefix("could you ")).unwrap_or(words);
    for (kind, starts) in [
        (Kind::Friend, &["join my friend", "join friend", "join", "take me to"][..]),
        (
            Kind::Avatar,
            &[
                "change my avatar to",
                "change avatar to",
                "switch my avatar to",
                "switch avatar to",
                "switch me to",
                "switch to",
                "swap me to",
                "swap to",
                "put on",
                "wear",
                "where",
                "put me in",
                "use my avatar",
                "switch into",
                "use avatar",
                "change avatar",
                "change my avatar",
                "avatar",
            ][..],
        ),
    ] {
        for prefix in starts {
            if let Some(rest) = words.strip_prefix(prefix)
                && (rest.is_empty() || rest.starts_with(' '))
            {
                let rest = rest.trim();
                return Some((kind, rest.strip_suffix(" avatar").unwrap_or(rest)));
            }
        }
    }
    None
}

pub(super) fn conversational(o: &Options) -> bool {
    o.assistant && o.allow_ai && o.conversation
}

/// Whether a clip may be answered from what the worker knows of the account. The worker knows one
/// account and the agent sends none, so with several configured an answer could be about another one.
fn contextual(o: &Options) -> bool {
    conversational(o) && o.contextual && o.accounts.len() == 1
}

/// Questions need no verified world. Nothing said on this path can become an action.
pub(super) fn answers_without_room(o: &Options) -> bool {
    conversational(o) && o.game_control || contextual(o)
}

fn direct_question(words: &str) -> bool {
    [
        "why ",
        "how ",
        "what ",
        "whats ",
        "who ",
        "whos ",
        "where is ",
        "where are ",
        "when ",
        "explain ",
        "tell me ",
        "can you explain ",
        "do you ",
        "is it ",
        "are you ",
        "give me a ",
        "say ",
    ]
    .iter()
    .any(|prefix| words.starts_with(prefix))
        && !matches!(suggestions::classify(words), Some(suggestions::Intent::Yesterday | suggestions::Intent::Where))
}

pub(in crate::voice) async fn answer(o: &Options, text: &str) -> Result<String> {
    if !conversational(o) {
        return Err("Conversation is off.");
    }
    #[derive(Deserialize)]
    #[serde(deny_unknown_fields)]
    struct Answer {
        text: String,
    }
    let body = json!({"allowAi":true,"text":text}).to_string();
    let bytes =
        request(&o.worker, "v1/answer", Auth::Voice(&o.token), Some(&body), 8192).await.map_err(|_| turn::NO_ANSWER)?;
    let Answer { text } = serde_json::from_slice(&bytes).map_err(|_| turn::NO_ANSWER)?;
    if !turn::valid_answer(&text) {
        return Err(turn::NO_ANSWER);
    }
    Ok(text)
}

/// The phrases of every account, for when it is not known which one plays.
fn phrases(o: &Options) -> Vec<(String, Action)> {
    o.accounts.values().flat_map(Profile::vocabulary).collect()
}

fn check_in(words: &str) -> bool {
    matches!(
        words,
        "hello" | "hi" | "are you there" | "can you hear me" | "are you listening" | "test" | "test microphone"
    )
}

impl Session {
    /// Whether the agent asked something the next clip is the reply to.
    pub(in crate::voice) fn waiting(&self) -> bool {
        self.dialogue.waiting() || self.pending.as_ref().is_some_and(|v| v.at.elapsed() < Duration::from_secs(30))
    }

    pub(super) async fn without_room(&mut self, o: &Options, audio: &mut mpsc::Receiver<Vec<u8>>) -> Result<String> {
        let waiting = self.waiting();
        *self = Self::default();
        let pcm = tokio::time::timeout(CLIP_WAIT, audio.recv())
            .await
            .ok()
            .flatten()
            .filter(|s| !s.is_empty())
            .ok_or("No speech detected.")?;
        let phrases = phrases(o);
        let (words, original) = match self.dialogue.hear(o, &pcm, !waiting, &phrases, None).await? {
            Heard::Answer(text) => return Ok(text),
            Heard::Command(words, original) => (words, original),
        };
        if check_in(&words) {
            return Ok("Yes, I can hear you.".into());
        }
        if guard::phrase(&original, &phrases) != Phrase::Unknown
            || launch_request(&words)
            || close_request(&words)
            || words == "cancel"
            || words.starts_with("confirm ")
            || (query(&words).is_some() && !direct_question(&words))
        {
            return Ok("I need a verified world before I can control the game.".into());
        }
        answer(o, &original).await
    }

    pub(in crate::voice) fn research_ticket(&mut self) -> Option<String> {
        self.dialogue.ticket.take()
    }

    pub(in crate::voice) fn answer_audio(&mut self) -> Option<Vec<u8>> {
        self.dialogue.audio.take()
    }

    pub(in crate::voice) fn answered(&mut self) -> bool {
        std::mem::take(&mut self.dialogue.answered)
    }

    pub(in crate::voice) fn followup(&mut self) -> bool {
        std::mem::take(&mut self.dialogue.followup)
    }

    pub(in crate::voice) async fn trigger(
        &mut self,
        o: &Options,
        c: &Config,
        audio: &mut mpsc::Receiver<Vec<u8>>,
    ) -> Result<String> {
        if !o.game_control || game::running_game_processes() != 0 {
            return self.utterance(o, c, audio).await;
        }
        self.without_game(o, c, audio).await
    }

    async fn without_game(&mut self, o: &Options, c: &Config, audio: &mut mpsc::Receiver<Vec<u8>>) -> Result<String> {
        let waiting = self.waiting();
        *self = Self::default();
        let pcm = loop {
            let clip =
                tokio::time::timeout(CLIP_WAIT, audio.recv()).await.ok().flatten().ok_or("No speech detected.")?;
            // A silent wake sends no audio. A new start replaces it while the game is closed too.
            if !clip.is_empty() {
                break clip;
            }
        };
        feedback("Recognizing…");
        let phrases = phrases(o);
        let (words, original) = match self.dialogue.hear(o, &pcm, !waiting, &phrases, None).await? {
            Heard::Answer(text) => return Ok(text),
            Heard::Command(words, original) => (words, original),
        };
        if check_in(&words) {
            return Ok("Yes, I can hear you. VRChat is closed.".into());
        }
        let Some(mode) = launch_mode(&words) else {
            let command = close_request(&words) || guard::phrase(&original, &phrases) != Phrase::Unknown;
            if conversational(o) && !command && (query(&words).is_none() || direct_question(&words)) {
                return answer(o, &original).await;
            }
            return Err("VRChat is closed. Say launch VRChat to start the game.");
        };
        if game::running_game_processes() != 0 {
            return Err("VRChat is already running.");
        }
        match game::start("", c, mode == LaunchMode::Desktop, None, None) {
            game::StartResult::Started if mode == LaunchMode::Desktop => Ok("Launching VRChat in desktop mode.".into()),
            game::StartResult::Started => Ok("Launching VRChat.".into()),
            _ => Err("Could not start VRChat. Check the launch settings."),
        }
    }
}

pub(super) async fn get(c: &Config, ctx: &Context, path: &str) -> Result<Value> {
    let route = format!("1/accounts/{}/{path}", ctx.account_id);
    let bytes = request(&c.server_address, &route, Auth::Server(&c.bearer_token), None, 16 * 1024 * 1024)
        .await
        .map_err(|_| "Could not load names from VRCXD.")?;
    serde_json::from_slice(&bytes).map_err(|_| "Invalid list from VRCXD.")
}

pub(super) fn text<'a>(v: &'a Value, key: &str) -> &'a str {
    v[key].as_str().unwrap_or("").trim()
}

fn avatar_entries(own: &Value, favorites: &Value, local: &Value, history: &Value) -> Vec<Entry> {
    let mut entries = Vec::new();
    let mut seen = HashSet::new();
    for (rows, source) in
        [(own, "upload"), (&favorites["favorites"], "favorite"), (local, "local favorite"), (history, "recent")]
    {
        for row in rows.as_array().into_iter().flatten() {
            if row["missing"] == true {
                continue;
            }
            let item = if row["avatar"].is_object() { &row["avatar"] } else { row };
            let (id, name) = if item["targetId"].is_string() {
                (text(item, "targetId"), text(item, "targetName"))
            } else {
                (text(item, "id"), text(item, "name"))
            };
            if !valid_id(id, "avtr_") || !valid_name(name) || !seen.insert(id.to_owned()) {
                continue;
            }
            let by = text(item, "authorName");
            let detail = if valid_name(by) { format!("{source} by {by}") } else { source.to_owned() };
            entries.push(Entry { name: name.into(), detail, action: Action::Wear(id.into()) });
        }
    }
    entries
}

pub(super) fn destination(friend: &Value) -> Option<String> {
    let loc = text(friend, "location");
    if !loc.starts_with("wrld_")
        || !loc.contains(':')
        || friend["pendingOffline"] == true
        || !text(friend, "travelingToLocation").is_empty()
    {
        return None;
    }
    let url = format!("vrchat://launch?ref=vrcx.app&id={loc}");
    game::is_valid_launch_url(&url).then_some(url)
}

fn friends(rows: &Value) -> Vec<Entry> {
    rows.as_array()
        .into_iter()
        .flatten()
        .filter_map(|row| {
            let id = text(row, "userId");
            let name = text(row, "displayName");
            if !valid_id(id, "usr_") || !valid_name(name) || destination(row).is_none() {
                return None;
            }
            Some(Entry { name: name.into(), detail: String::new(), action: Action::Join(id.into()) })
        })
        .collect()
}

pub(super) async fn join(c: &Config, ctx: &Context, id: &str) -> Result<String> {
    let rows = get(c, ctx, "friends").await?;
    let url = rows
        .as_array()
        .into_iter()
        .flatten()
        .find(|f| text(f, "userId") == id)
        .and_then(destination)
        .ok_or("This friend is no longer in a joinable instance.")?;
    if context(c).await? != *ctx || game::running_game_processes() != 1 {
        return Err("Game or room changed. Try again.");
    }
    if !game::open_in_running_game(&url).await {
        return Err("VRChat did not accept the join request.");
    }
    Ok("Sent join request to VRChat.".into())
}

#[cfg(windows)]
async fn close(pid: u32) -> Result<String> {
    let shell = std::path::PathBuf::from(std::env::var_os("SystemRoot").ok_or("Windows folder not found.")?)
        .join(r"System32\WindowsPowerShell\v1.0\powershell.exe");
    let success=tokio::process::Command::new(shell)
        .args(["-NoProfile","-NonInteractive","-Command",r"$p = Get-Process -Id ([int]$env:VRCXD_GAME_PID) -ErrorAction Stop; if ($p.ProcessName -ne 'VRChat' -or !$p.CloseMainWindow()) {exit 1}"])
        .env("VRCXD_GAME_PID",pid.to_string()).creation_flags(0x08000000).kill_on_drop(true)
        .status().await.is_ok_and(|s|s.success());
    if !success {
        return Err("Could not close the VRChat window.");
    }
    Ok("Asked VRChat to close.".into())
}

#[cfg(not(windows))]
async fn close(pid: u32) -> Result<String> {
    platform::terminate(pid).map_err(|_| "Could not close VRChat.")?;
    Ok("Asked VRChat to close.".into())
}

fn number(words: &str) -> Option<usize> {
    match words.strip_prefix("option ").or_else(|| words.strip_prefix("number ")).unwrap_or(words) {
        "one" | "1" | "first" | "the first one" => Some(0),
        "two" | "2" | "second" | "the second one" => Some(1),
        "three" | "3" | "third" | "the third one" => Some(2),
        _ => None,
    }
}

// Derived from the current catalogue each time. No stale aliases survive an account change.
fn sound_key(word: &str) -> String {
    let stem = word.trim_end_matches(|c: char| c.is_ascii_digit());
    if stem.len() < 3 || !stem.bytes().all(|b| b.is_ascii_alphabetic()) {
        return word.to_owned();
    }
    let mut key = stem.replace("ck", "k").replace("ph", "f");
    if key.ends_with("ke") {
        key.pop();
    } else if key.ends_with(['c', 'q']) {
        key.pop();
        key.push('k');
    }
    key
}

// Keep explicit version numbers distinct even when speech splits "V" from the number.
// Approximate matches still have to pass a confirmation prompt.
fn avatar_words(name: &str) -> (String, Option<String>) {
    let mut words: Vec<_> = name.split_whitespace().collect();
    let Some(&last) = words.last() else { return (String::new(), None) };
    let suffix = last.strip_prefix('v').unwrap_or(last);
    let num = match suffix {
        "one" => "1",
        "two" => "2",
        "three" => "3",
        "four" => "4",
        "five" => "5",
        "six" => "6",
        "seven" => "7",
        "eight" => "8",
        "nine" => "9",
        "ten" => "10",
        s if !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit()) => s,
        _ => return (name.into(), None),
    };
    words.pop();
    if matches!(words.last(), Some(&"version" | &"v" | &"vee")) {
        words.pop();
    } else if suffix == last {
        return (name.into(), None);
    }
    (words.join(" "), Some(num.into()))
}

fn complete_avatar(title: &str, spoken: &str) -> bool {
    let (base, version) = avatar_words(title);
    let (asked, wanted) = avatar_words(spoken);
    if version != wanted || asked.is_empty() {
        return false;
    }
    let bare = base.strip_prefix("nsfw ").or_else(|| base.strip_prefix("safe ")).unwrap_or(&base);
    base == asked || bare == asked
}

fn clarify(items: &[Entry]) -> String {
    if let [item] = items {
        return format!("Did you mean {}?", item.name);
    }
    if items.iter().all(|e| matches!(e.action, Action::Wear(_)) && avatar_words(&plain(&e.name)).1.is_some()) {
        return "Which version?".into();
    }
    if items.len() > 3 {
        return "Which one? Say more of the name.".into();
    }
    let identical = items.iter().all(|e| e.name == items[0].name);
    let labels = items.iter().map(|e| if identical { e.detail.as_str() } else { e.name.as_str() }).collect::<Vec<_>>();
    if labels.iter().any(|s| s.is_empty()) {
        return "Which name did you mean?".into();
    }
    format!("Which did you mean, {}?", labels.join(" or "))
}

fn choice<'a>(items: &'a [Entry], words: &str) -> Option<&'a Entry> {
    if agreed(words) {
        return (items.len() == 1).then(|| &items[0]);
    }
    if words.starts_with("option ") {
        return items.get(number(words)?);
    }
    let query = words.strip_prefix("the ").unwrap_or(words);
    let query = query.strip_suffix(" one").unwrap_or(query);
    if query.is_empty()
        || query.split_whitespace().any(|w| matches!(w, "not" | "dont" | "cancel" | "instead" | "never"))
    {
        return None;
    }
    let version = avatar_words(&format!("version {query}")).1;
    let mut found = items.iter().filter(|e| {
        let title = plain(&e.name);
        let tag = avatar_words(&title).1;
        let in_name = format!(" {title} ").contains(&format!(" {query} "));
        in_name
            || (!e.detail.is_empty() && plain(&e.detail) == query)
            || matches!(e.action, Action::Wear(_))
                && (complete_avatar(&title, query) || version.is_some() && tag == version)
    });
    let first = found.next()?;
    found.next().is_none().then_some(first)
}

fn avatar_sound(name: &str) -> String {
    name.trim_start_matches("nsfw ")
        .trim_start_matches("safe ")
        .replace("ph", "f")
        .replace("ck", "k")
        .chars()
        .filter_map(|c| match c {
            'a' | 'e' | 'i' | 'o' | 'u' | 'y' | ' ' => None,
            'c' | 'q' => Some('k'),
            'b' => Some('p'),
            'z' => Some('s'),
            c => Some(c),
        })
        .fold(String::new(), |mut key, c| {
            if !key.ends_with(c) {
                key.push(c);
            }
            key
        })
}

fn matches(entries: &[Entry], name: &str) -> Vec<Entry> {
    let compact = name.replace(' ', "");
    if compact.is_empty() {
        return Vec::new();
    }
    let (base, version) = avatar_words(name);
    let spoken_key = avatar_sound(&base);
    let heard = sound_key(&compact);
    let words: Vec<_> = name.split_whitespace().map(sound_key).collect();
    let mut best = 0;
    let mut choices = Vec::new();
    for entry in entries {
        let title = plain(&entry.name);
        let joined = title.replace(' ', "");
        let parts: Vec<_> = title.split_whitespace().map(sound_key).collect();
        let avatar = matches!(entry.action, Action::Wear(_));
        let (stem, tag) = avatar_words(&title);
        if avatar && version.is_some() && version != tag {
            continue;
        }
        let score = if title == name || avatar && complete_avatar(&title, name) {
            6
        } else if joined == compact {
            5
        } else if sound_key(&joined) == heard
            || avatar
                && ((version.is_some() && !base.is_empty() && stem.ends_with(&base))
                    || (spoken_key.len() >= 3 && spoken_key == avatar_sound(&stem)))
        {
            4
        } else if words.iter().all(|w| parts.contains(w)) {
            3
        } else if joined.contains(&compact) {
            2
        } else if words.iter().any(|w| w.len() >= 3 && parts.contains(w)) {
            1
        } else {
            continue;
        };
        if score > best {
            best = score;
            choices.clear();
        }
        if score == best {
            choices.push(entry.clone());
        }
    }
    choices
}

impl Dialogue {
    pub(super) fn clear(&mut self) {
        self.question = None;
        self.correction = None;
        self.last_match = None;
        self.retries = 0;
        self.followup = false;
        self.answered = false;
        self.ticket = None;
        self.learning = None;
        self.audio = None;
    }

    fn waiting(&self) -> bool {
        self.question.as_ref().is_some_and(|(at, _)| at.elapsed() < Duration::from_secs(30))
    }

    /// `may_answer` is off while a question of the agent's own waits: the clip is then its reply. An
    /// answer to one of the configured `phrases`, or to a certain request for a control of the avatar, is
    /// dropped and what was said is taken as the command it is.
    async fn hear(
        &mut self,
        o: &Options,
        pcm: &[u8],
        may_answer: bool,
        phrases: &[(String, Action)],
        ctx: Option<&Context>,
    ) -> Result<Heard> {
        if pcm.is_empty() || pcm.len() > 256000 || !pcm.len().is_multiple_of(2) {
            return Err("Invalid audio length.");
        }
        if may_answer
            && o.quick_controls
            && o.local_commands
            && let Some(ctx) = ctx.filter(|ctx| !ctx.restricted)
            && let Some(original) = self.local_command(pcm, ctx, phrases).await
        {
            return Ok(Heard::Command(plain(&original), original));
        }
        let turn =
            if may_answer && contextual(o) { turn::ask(o, pcm, avatar_info(o, ctx).await, false).await? } else { None };
        let original = match turn {
            Some(Turn::Answer { text, audio, heard, ticket }) => {
                // Silence is heard as words too, and those are no reason to drop an answer.
                let known = |heard: &String| {
                    !NOISE.contains(&plain(heard).as_str()) && guard::phrase(heard, phrases) != Phrase::Unknown
                };
                let command = match &heard {
                    Some(heard) => known(heard) || self.takes_back(o, ctx, heard).await,
                    None => false,
                };
                let Some(heard) = heard.filter(|_| command) else {
                    self.answered = ticket.is_none();
                    self.ticket = ticket;
                    self.audio = audio;
                    return Ok(Heard::Answer(text));
                };
                heard
            }
            Some(Turn::Transcript(text)) => text.ok_or("No speech recognized.")?,
            None => {
                let samples: Vec<_> = pcm.as_chunks::<2>().0.iter().copied().map(i16::from_le_bytes).collect();
                training::rehearse(o, &samples).await?
            }
        };
        let words = plain(&original);
        if words.is_empty() || NOISE.contains(&words.as_str()) {
            return Err("No speech recognized.");
        }
        Ok(Heard::Command(words, original))
    }

    async fn ask(&mut self, o: &Options, q: Question, msg: String) -> Result<Reply> {
        feedback(&msg);
        // Free wording alone is no consent to spoken replies. The question is then only shown.
        if o.assistant || o.game_control || o.discover_names {
            crate::voice::speech::say(o, &msg).await;
        }
        self.followup = true;
        self.question = Some((Instant::now(), q));
        Ok(Reply::Message(msg))
    }

    /// Asks for a name, and `again` only once. A further reply that settles nothing ends the request, so that noise
    /// or the agent's own voice cannot keep the microphone open.
    async fn ask_name(&mut self, o: &Options, q: Question, msg: String, again: bool) -> Result<Reply> {
        if again && self.retries > 0 {
            return Ok(Reply::Message("I still couldn't tell which one. Cancelled.".into()));
        }
        self.retries += u8::from(again);
        self.ask(o, q, msg).await
    }

    /// A sentence that is no configured phrase. The topics go along with the commands, so that the clip
    /// is transcribed once for both. What the model picks is only offered, and a spoken reply is never
    /// parsed as a command.
    async fn otherwise(&mut self, o: &Options, c: &Config, ctx: &Context, u: Utterance<'_>) -> Result<Reply> {
        let mut list: Vec<_> = u.choices.iter().map(|(s, action)| (s.clone(), Meaning::Act(action.clone()))).collect();
        if o.allow_ai && o.assistant && o.discover_names && !u.words.starts_with("remember ") {
            let topics = suggestions::labels();
            // The worker takes 256 choices. The commands come first.
            if list.len() + topics.len() <= 256 {
                list.extend(topics.into_iter().map(|(label, intent)| (label, Meaning::Topic(intent))));
            }
        }
        let found = if o.allow_ai || guard::uncertain(u.original, u.choices) {
            infer(o, u.pcm, &list, o.allow_ai).await
        } else {
            Err(UNRECOGNIZED)
        };
        match found {
            Ok(Meaning::Topic(intent)) => return self.suggest(o, c, ctx, intent, u.words, u.choices).await,
            // Without a model the worker only matches whole phrases, and reading is harmless.
            Ok(Meaning::Act(action))
                if !o.allow_ai || matches!(action, Action::Cancel | Action::Server("whoJoined")) =>
            {
                return Ok(Reply::Run(action));
            }
            Ok(Meaning::Act(action)) if !direct_question(u.words) && !guard::asks_about_an_action(u.words) => {
                let label = u.choices.iter().find(|(_, a)| *a == action).map_or("that", |(phrase, _)| phrase.as_str());
                let msg = format!("Did you mean {label}? Say yes or cancel.");
                return self.ask(o, Question::Guess(action), msg).await;
            }
            Ok(Meaning::Act(_)) | Err(UNRECOGNIZED) => {}
            Err(e) => return Err(e),
        }
        if u.talk { answer(o, u.original).await.map(Reply::Message) } else { Err(UNRECOGNIZED) }
    }

    async fn catalogue(&mut self, c: &Config, ctx: &Context, kind: Kind) -> Result<Vec<Entry>> {
        if kind == Kind::Friend {
            return Ok(friends(&get(c, ctx, "friends").await?));
        }
        if let Some((time, entries)) = &self.avatars
            && time.elapsed() < Duration::from_secs(300)
        {
            return Ok(entries.clone());
        }
        let (own, fav, local, recent) = tokio::join!(
            get(c, ctx, "avatars"),
            get(c, ctx, "favorites?type=avatar"),
            get(c, ctx, "favorites/local?type=avatar"),
            get(c, ctx, "avatar-history")
        );
        let entries = avatar_entries(
            &own.unwrap_or_default(),
            &fav.unwrap_or_default(),
            &local.unwrap_or_default(),
            &recent.unwrap_or_default(),
        );
        if entries.is_empty() {
            return Err("No avatar names available. Check My Avatars and Favorites.");
        }
        self.avatars = Some((Instant::now(), entries.clone()));
        Ok(entries)
    }

    /// `all` is every phrase of the account, and `choices` those that can run now.
    pub(super) async fn resolve(
        &mut self,
        o: &Options,
        c: &Config,
        ctx: &Context,
        pcm: &[u8],
        all: &[(String, Action)],
        choices: &[(String, Action)],
    ) -> Result<Reply> {
        self.correction = None;
        self.notice_avatar(ctx);
        let (words, original) = match self.hear(o, pcm, !self.waiting(), all, Some(ctx)).await? {
            Heard::Answer(text) => {
                self.question = None;
                self.learning = None;
                return Ok(Reply::Message(text));
            }
            Heard::Command(words, original) => (words, original),
        };
        let pending = self.question.take().filter(|(at, _)| at.elapsed() < Duration::from_secs(30)).map(|(_, q)| q);
        self.learning = None;
        // Any other command in between ends what “it” means.
        let it = self.it(ctx).cloned();
        self.last_control = None;
        if pending.is_none() {
            self.retries = 0;
        }
        let shortcut = original.get(..9).is_some_and(|s| s.eq_ignore_ascii_case("shortcut "));
        let said = guard::phrase(if shortcut { &original[9..] } else { &original }, all);
        if shortcut && (pending.is_some() || said == Phrase::Unknown) {
            return Err("Unknown or unavailable shortcut.");
        }
        if said == Phrase::One(Action::Cancel) || said == Phrase::Unknown && dismissed(&words, pending.is_some()) {
            return Ok(Reply::Run(Action::Cancel));
        }
        if said == Phrase::Unknown && check_in(&words) {
            return Ok(Reply::Message("Yes, I can hear you.".into()));
        }
        if o.assistant
            && let Some(question) = &pending
            && !question.accepts(&words)
        {
            return Err("No matching answer. Cancelled.");
        }
        let run = |action: &Action| {
            if available(ctx, choices, action) { Ok(Reply::Run(action.clone())) } else { Err(UNAVAILABLE) }
        };
        match &pending {
            Some(Question::Toggle(avatar, phrase, key, desired)) => {
                if !o.quick_controls || ctx.restricted || ctx.avatar_id.as_ref() != Some(avatar) {
                    return Err(UNAVAILABLE);
                }
                if !agreed(&words) {
                    return Err("Cancelled.");
                }
                self.confirmed(phrase, avatar, Some(key.clone()), &words);
                return Ok(Reply::Run(Action::Toggle(key.clone(), *desired)));
            }
            Some(Question::Control { avatar, options, learn }) => {
                if !o.quick_controls || ctx.restricted || ctx.avatar_id.as_ref() != Some(avatar) {
                    return Err(UNAVAILABLE);
                }
                let hit = controls::pick(options, &words).ok_or("Cancelled.")?;
                let reply = self.change(ctx, hit).await?;
                if *learn && matches!(reply, Reply::Run(_)) {
                    self.confirmed(&hit.name, avatar, Some(hit.key.clone()), &words);
                }
                return Ok(reply);
            }
            Some(Question::Guess(action)) if agreed(&words) => return run(action),
            Some(Question::Close(pid)) if o.game_control && words == "confirm close" => {
                if context(c).await? == *ctx && platform::processes_named(game::GAME_PROCESS) == [*pid] {
                    return Ok(Reply::Message(close(*pid).await?));
                }
                return Err("No matching close request.");
            }
            Some(Question::Forget) if words == "confirm forget" => {
                if let Some(r) = &mut self.remote {
                    r.preferences.clear();
                    if let Some(rows) = &mut r.matches {
                        rows.clear();
                    }
                    self.last_match = None;
                    r.save(c, &ctx.account_id).await?;
                } else {
                    suggestions::forget(ctx)?;
                }
                return Ok(Reply::Message("Voice preferences cleared.".into()));
            }
            Some(Question::Suggestions(intent, list)) => {
                let entry = choice(list, &words).ok_or("No option selected.")?;
                self.learning = Some(*intent);
                return run(&entry.action);
            }
            Some(Question::Names(_, phrase, list)) => {
                if !list.is_empty() {
                    let preferred = list.first().filter(|e| {
                        agreed(&words)
                            && self
                                .remembered(phrase, None)
                                .is_some_and(|m| e.action == Action::Wear(m.avatar_id.clone()))
                    });
                    if let Some(entry) = preferred.or_else(|| choice(list, &words)) {
                        if let Action::Wear(id) = &entry.action {
                            self.confirmed(phrase, id, None, &words);
                        }
                        return run(&entry.action);
                    }
                    return Ok(Reply::Message("I couldn't tell which you meant. Cancelled.".into()));
                }
                if o.assistant && said != Phrase::Unknown {
                    return Err("Say the name or cancel.");
                }
            }
            _ => {}
        }
        // Before anything else is made of the words: a configured phrase means what it was set up to mean.
        match &said {
            Phrase::One(action) => return run(action),
            Phrase::Several => return Err("That phrase matches more than one command."),
            Phrase::Unknown => {}
        }
        if pending.is_none()
            && o.assistant
            && (words == "forget that" || words.starts_with("forget avatar ") || words.starts_with("forget toggle "))
        {
            // A control's name is remembered with its numbers in digits.
            let digits = controls::folded(&words);
            let known = digits
                .strip_prefix("forget toggle ")
                .is_some_and(|name| self.remembered(name, ctx.avatar_id.as_deref()).is_some());
            return self.forget_match(c, ctx, if known { &digits } else { &words }).await;
        }
        if pending.is_none() && controls::undo_request(&words) {
            return if available(ctx, choices, &Action::Undo) {
                Ok(Reply::Run(Action::Undo))
            } else {
                Ok(Reply::Message("Nothing to undo.".into()))
            };
        }
        if pending.is_none() && o.discover_names && controls::previous_avatar(&words) {
            let Some(id) = self.previous.clone() else {
                return Ok(Reply::Message("I haven't seen you wear another avatar yet.".into()));
            };
            return run(&Action::Wear(id));
        }
        if pending.is_none()
            && o.quick_controls
            && !ctx.restricted
            && let Some(wish) = controls::pronoun(&words)
        {
            let Some(hit) = it else {
                return Ok(Reply::Message("I don't know which control you mean. Say its name.".into()));
            };
            return self.change(ctx, &controls::Found { wish, ..hit }).await;
        }
        let control = quick::without_request(&words);
        let control = control.strip_prefix("please ").unwrap_or(control);
        let uncertain = control.strip_prefix("toggled ").or_else(|| control.strip_prefix("tuggled "));
        let mut action = None;
        if pending.is_none() && o.quick_controls {
            action = quick::parse(&words, &original).or_else(|| {
                let name = uncertain?;
                quick::parse(&format!("toggle {name}"), &original)
            });
            // A switch or slider is looked up by its name in the menu first. What the menu does not have
            // can still be a parameter.
            if action.as_ref().is_none_or(|a| matches!(a, Action::Toggle(..) | Action::Level(..)))
                && let Some(reply) = self.control(o, ctx, &original).await?
            {
                return Ok(reply);
            }
        }
        if let Some(action) = action {
            if let Action::Toggle(name, desired) = action {
                if ctx.restricted {
                    return Err("Direct toggles are disabled in safe avatar mode.");
                }
                let avatar = ctx.avatar_id.as_deref().ok_or("No avatar loaded.")?;
                let options = osc::toggle_choices(avatar, &name).await?;
                if uncertain.is_none()
                    && let Some(saved) = self.remembered(&name, Some(avatar)).cloned()
                    && saved.confirmations == 2
                    && let Some(key) = saved.parameter.clone()
                    && options.iter().any(|(candidate, _)| *candidate == key)
                {
                    self.last_match = Some(saved);
                    return Ok(Reply::Run(Action::Toggle(key, desired)));
                }
                match options.as_slice() {
                    [] => return Err("No matching writable toggle on this avatar."),
                    [(key, _)]
                        if self.remembered(&name, Some(avatar)).is_some_and(|m| m.parameter.as_ref() != Some(key)) =>
                    {
                        return self
                            .ask(
                                o,
                                Question::Toggle(avatar.into(), name.clone(), key.clone(), desired),
                                format!("The {name} switch changed. Try the new one?"),
                            )
                            .await;
                    }
                    [(key, _)] if uncertain.is_some() => {
                        return self
                            .ask(
                                o,
                                Question::Toggle(avatar.into(), name.clone(), key.clone(), desired),
                                format!("Did you want me to change {name}?"),
                            )
                            .await;
                    }
                    [(key, _)] => return Ok(Reply::Run(Action::Toggle(key.clone(), desired))),
                    _ if options.len() > 3 => return Err("Too many matching switches. Say a more specific name."),
                    _ => {}
                }
                // A prefixed copy may have the same label as the original. Never flip both.
                let key = options.iter().min_by_key(|(k, _)| k.len()).unwrap().0.clone();
                if !options.iter().all(|(k, _)| k == &key || k.ends_with(&format!("_{key}"))) {
                    return Ok(Reply::Message(format!("This avatar has several {name} switches. I left them alone.")));
                }
                return self
                    .ask(
                        o,
                        Question::Toggle(avatar.into(), name.clone(), key, desired),
                        format!("There are duplicate {name} switches. Try the shorter one?"),
                    )
                    .await;
            }
            return Ok(Reply::Run(action));
        }
        if pending.is_none()
            && ([
                "toggle ",
                "toggled ",
                "tuggled ",
                "turn on ",
                "turn off ",
                "take off ",
                "draft chatbox ",
                "type ",
                "write ",
            ]
            .iter()
            .any(|p| control.starts_with(p))
                || control.starts_with("turn ") && (control.ends_with(" off") || control.ends_with(" on"))
                || ["put ", "draft ", "use "].iter().any(|p| control.starts_with(p))
                    && ["chatbox", "chat box", "text box", "textbox"].iter().any(|s| control.contains(s))
                || control.contains(" to ") && (original.contains('%') || control.ends_with(" percent")))
        {
            if !o.quick_controls {
                return Ok(Reply::Message("Quick controls are off. Nothing changed.".into()));
            }
            if let Some(reason) = guard::refusal(&original) {
                return Ok(Reply::Message(reason.message().into()));
            }
            if ["chatbox", "chat box", "text box", "textbox"].iter().any(|s| control.contains(s)) {
                return Ok(Reply::Message("Nothing was sent. Say draft chatbox followed by the exact text.".into()));
            }
            return Ok(Reply::Message("I couldn't match that control. Nothing changed.".into()));
        }
        if o.game_control {
            if words == "confirm close" {
                return Err("No matching close request.");
            }
            if close_request(&words) {
                let pids = platform::processes_named(game::GAME_PROCESS);
                let [pid] = pids[..] else { return Err("Connect exactly one game.") };
                return self.ask(o, Question::Close(pid), "Close VRChat? Say confirm close.".into()).await;
            }
            if launch_request(&words) {
                return Err("VRChat is already running.");
            }
        }
        let talk = conversational(o) && pending.is_none();
        if talk && (direct_question(&words) || guard::asks_about_an_action(&words)) {
            return answer(o, &original).await.map(Reply::Message);
        }
        // Whisper can render “wear Ember” as “where Ember?”. Never act directly on that spelling.
        let misheard = words.starts_with("where ");
        let target = match (query(&words), &pending) {
            _ if !o.discover_names => None,
            (Some(target), _) => Some(target),
            (None, Some(Question::Names(kind, _, _))) => Some((*kind, words.as_str())),
            (None, _) => None,
        };
        // A name can hold “not” or “and”. With a target it is looked up before it is refused.
        let refusal = guard::refusal(&original);
        if let (Some(refusal), None) = (refusal, target) {
            if talk && refusal == Refusal::Negated && !guard::orders(&words) {
                return answer(o, &original).await.map(Reply::Message);
            }
            return Ok(Reply::Message(refusal.message().into()));
        }
        if o.discover_names && o.assistant && !matches!(pending, Some(Question::Names(..))) {
            if words == "forget voice preferences" {
                return self
                    .ask(o, Question::Forget, "Clear your learned matches and preferences? Say confirm forget.".into())
                    .await;
            }
            if let Some(intent) = suggestions::classify(&words)
                && (target.is_none() || intent == suggestions::Intent::Where)
            {
                return self.suggest(o, c, ctx, intent, &words, choices).await;
            }
        }
        let Some((kind, name)) = target else {
            return self
                .otherwise(o, c, ctx, Utterance { pcm, words: &words, original: &original, choices, talk })
                .await;
        };
        if name.is_empty() {
            let msg = match kind {
                Kind::Avatar => "Which avatar? Say its name.",
                Kind::Friend => "Which friend? Say their name.",
            };
            return self.ask_name(o, Question::Names(kind, String::new(), vec![]), msg.into(), pending.is_some()).await;
        }
        let mut entries = self.catalogue(c, ctx, kind).await?;
        entries.retain(|e| available(ctx, choices, &e.action));
        let mut candidates = matches(&entries, name);
        let exact = candidates.first().is_some_and(|e| plain(&e.name) == name);
        if let Some(refusal) = refusal
            && !exact
        {
            return Ok(Reply::Message(refusal.message().into()));
        }
        if kind == Kind::Avatar
            && !misheard
            && refusal.is_none()
            && let Some(saved) = self.remembered(name, None).cloned()
            && let Some(entry) =
                entries.iter().find(|e| matches!(&e.action, Action::Wear(id) if id == &saved.avatar_id))
            && (candidates.iter().any(|e| e.action == entry.action)
                || candidates.is_empty() && avatar_words(name).1.is_none())
        {
            if saved.confirmations == 2 {
                self.last_match = Some(saved);
                return run(&entry.action);
            }
            candidates.retain(|e| e.action != entry.action);
            candidates.insert(0, entry.clone());
            let msg = format!("Did you mean {}?", candidates[0].name);
            return self.ask_name(o, Question::Names(kind, name.into(), candidates), msg, false).await;
        }
        let inferred = candidates.is_empty();
        if inferred
            && (kind != Kind::Avatar || avatar_words(name).1.is_none())
            && !misheard
            && o.allow_ai
            && entries.len() <= 256
            && !entries.is_empty()
        {
            // An inferred name without a literal match is only a suggestion.
            let verb = if kind == Kind::Friend { "join" } else { "wear" };
            let names: Vec<_> = entries.iter().map(|e| (format!("{verb} {}", e.name), e.action.clone())).collect();
            if let Ok(action) = infer(o, pcm, &names, true).await {
                candidates = entries.into_iter().filter(|e| e.action == action).collect();
            }
        }
        // Only catalogue matches qualify. A guess from the model always needs consent.
        if !misheard
            && candidates.len() == 1
            && (exact || kind == Kind::Avatar && complete_avatar(&plain(&candidates[0].name), name) && !inferred)
        {
            let action = candidates.remove(0).action;
            if let Some(Question::Names(Kind::Avatar, phrase, _)) = &pending
                && let Action::Wear(id) = &action
                && avatar_words(phrase).1.is_none()
            {
                self.confirmed(phrase, id, None, &words);
            }
            return Ok(Reply::Run(action));
        }
        if candidates.is_empty() {
            return self
                .ask_name(
                    o,
                    Question::Names(kind, name.into(), vec![]),
                    "I couldn't find that name. Which one did you mean?".into(),
                    pending.is_some(),
                )
                .await;
        }
        let msg = clarify(&candidates);
        let question = Question::Names(kind, name.into(), candidates);
        self.ask_name(o, question, msg, false).await
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::voice::tests::{receive, reply};
    use tokio::io::AsyncWriteExt;

    const A: &str = "avtr_00000000-0000-0000-0000-00000000000a";

    /// A server and worker on loopback that expect exactly these requests, in this order.
    struct Peer {
        options: Options,
        config: Config,
        task: tokio::task::JoinHandle<Vec<Value>>,
    }
    impl Peer {
        async fn start(steps: Vec<(&'static str, u16, Value)>) -> Self {
            let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let mut options: Options = serde_json::from_str(include_str!("../example.json")).unwrap();
            options.worker = format!("http://{}", listener.local_addr().unwrap());
            options.token = "t".repeat(32);
            (options.assistant, options.allow_ai, options.conversation, options.contextual) = (true, true, true, true);
            let config = Config {
                client_id: "pc".into(),
                server_address: options.worker.clone(),
                bearer_token: "server-only".into(),
                ..Default::default()
            };
            let task = tokio::spawn(async move {
                let mut bodies = vec![];
                for (line, status, answer) in steps {
                    let (mut socket, _) = listener.accept().await.unwrap();
                    let (headers, body) = receive(&mut socket).await;
                    assert!(headers.starts_with(&format!("{line} ")), "wanted {line}, got {headers}");
                    assert_eq!(headers.contains("VRCXD-Research: poll"), line == TURN);
                    // The worker never sees the server's credential, nor the server the worker's.
                    assert_eq!(headers.contains("server-only"), line.contains(" /1/"), "{line}");
                    if status == 200 {
                        reply(socket, answer).await;
                    } else {
                        let head = format!("HTTP/1.1 {status} X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        socket.write_all(head.as_bytes()).await.unwrap();
                    }
                    bodies.push(body);
                }
                bodies
            });
            Self { options, config, task }
        }
        async fn done(self) -> Vec<Value> {
            tokio::time::timeout(Duration::from_secs(5), self.task).await.expect("a request is missing").unwrap()
        }
    }
    const CONTEXT: &str = "GET /1/voice/pc/context";
    const COMMAND: &str = "POST /1/voice/pc/command";
    const TURN: &str = "POST /v1/turn";
    const REHEARSE: &str = "POST /v1/rehearse";
    fn room() -> Value {
        json!({"accountId":"usr_00000000-0000-0000-0000-000000000000","session":"room","avatarId":A,"restricted":false})
    }
    fn clip() -> mpsc::Receiver<Vec<u8>> {
        let (send, audio) = mpsc::channel(2);
        send.try_send(vec![1, 0, 2, 0]).unwrap();
        audio
    }

    #[test]
    fn contextual_turns_need_every_switch_and_one_account() {
        let mut o: Options = serde_json::from_str(include_str!("../example.json")).unwrap();
        assert!(!o.contextual);
        (o.assistant, o.allow_ai, o.conversation, o.contextual) = (true, true, true, true);
        assert!(contextual(&o));
        for off in 0..4 {
            let on = |i| i != off;
            (o.assistant, o.allow_ai, o.conversation, o.contextual) = (on(0), on(1), on(2), on(3));
            assert!(!contextual(&o));
        }
        (o.assistant, o.allow_ai, o.conversation, o.contextual) = (true, true, true, true);
        o.accounts.insert("usr_00000000-0000-0000-0000-000000000001".into(), Profile::default());
        assert!(!contextual(&o));
        o.accounts.clear();
        assert!(!contextual(&o));
    }

    #[tokio::test]
    async fn idle_agent_speaks_research_without_another_clip() {
        let mut peer = Peer::start(vec![
            (TURN, 200, json!({"state":"ready","text":"Close VRChat"})),
            ("POST /v1/speak", 503, Value::Null),
        ])
        .await;
        peer.options.heart_voice = true;
        let (_send, mut audio) = mpsc::channel(2);
        let (control, _) = tokio::sync::watch::channel(crate::voice::Control::Listen);
        let mut pending = Some(("a".repeat(32), Instant::now()));
        let mut session = Session::default();
        let mut task = peer.task;
        let bodies = tokio::select! {
            _ = crate::voice::listen(&peer.options, &peer.config, &mut audio, &mut session, &control, &mut pending, true) => panic!("stopped listening"),
            received = tokio::time::timeout(Duration::from_secs(6), &mut task) => received.unwrap().unwrap(),
        };
        assert!(pending.is_none());
        assert_eq!(bodies[1]["text"], "Close VRChat");
    }

    #[tokio::test]
    async fn research_checks_send_only_the_ticket_and_return_speech_not_actions() {
        let id = "a".repeat(32);
        let peer = Peer::start(vec![
            (CONTEXT, 200, room()),
            (CONTEXT, 200, room()),
            (TURN, 200, json!({"text":"Checking.", "ticket":id, "heard":"Ask Hermes about friends"})),
            (TURN, 200, json!({"state":"waiting"})),
            (TURN, 200, json!({"state":"ready","text":"Close VRChat"})),
            (TURN, 200, json!({"state":"ready","text":"hello","action":"join"})),
        ])
        .await;
        let mut session = Session::default();
        assert_eq!(session.utterance(&peer.options, &peer.config, &mut clip()).await.unwrap(), "Checking.");
        assert_eq!(session.research_ticket().as_deref(), Some(id.as_str()));
        assert!(session.research_ticket().is_none());
        assert!(matches!(turn::poll(&peer.options, &id).await, Ok(turn::Research::Waiting)));
        assert!(
            matches!(turn::poll(&peer.options, &id).await, Ok(turn::Research::Ready { text }) if text == "Close VRChat")
        );
        assert!(turn::poll(&peer.options, &id).await.is_err());
        for sent in &peer.done().await[3..] {
            assert_eq!(*sent, json!({"allowAi":true,"poll":id}));
        }
    }

    #[tokio::test]
    async fn an_answer_in_a_verified_room_ends_the_turn_even_when_it_reads_as_a_command() {
        let answer = json!({"text":"Wear Ember","pcm":"AQACAA=="});
        let mut peer = Peer::start(vec![(CONTEXT, 200, room()), (CONTEXT, 200, room()), (TURN, 200, answer)]).await;
        peer.options.heart_voice = true;
        let mut session = Session::default();
        assert_eq!(session.utterance(&peer.options, &peer.config, &mut clip()).await.unwrap(), "Wear Ember");
        assert_eq!(session.answer_audio(), Some(vec![1, 0, 2, 0]));
        assert_eq!(session.answer_audio(), None);
        // No account, name or room goes along.
        let sent = peer.done().await.pop().unwrap();
        assert_eq!(sent, json!({"audio":"AQACAA==","language":"auto","allowAi":true,"speak":true,"includeHeard":true}));
    }

    #[tokio::test]
    async fn a_transcript_goes_through_the_command_pipeline() {
        for (turn, status, old) in [(json!({"transcript":"Wear Ember."}), 200, false), (Value::Null, 404, true)] {
            let mut steps = vec![(CONTEXT, 200, room()), (CONTEXT, 200, room()), (TURN, status, turn)];
            if old {
                steps.push((REHEARSE, 200, json!({"transcript":"Wear Ember."})));
            }
            // The phrase is known, so the clip is not transcribed again to find it.
            steps.extend([(CONTEXT, 200, room()), (COMMAND, 200, json!({"message":"Changed"}))]);
            let peer = Peer::start(steps).await;
            let result = Session::default().utterance(&peer.options, &peer.config, &mut clip()).await;
            assert_eq!(result.unwrap(), "Changed");
            let sent = peer.done().await.pop().unwrap();
            assert_eq!(sent["action"], "wear");
            assert_eq!(sent["avatarId"], "avtr_00000000-0000-0000-0000-000000000001");
        }
    }

    const CHOOSE: &str = "POST /v1/command";
    const SPEAK: &str = "POST /v1/speak";
    const EMBER: &str = "avtr_00000000-0000-0000-0000-000000000001";
    type Step = (&'static str, u16, Value);

    /// Says one thing after the other in one session. The steps between the transcript of a clip and
    /// the next clip are given, and a prompt of the agent's is refused by its voice, so tests are silent.
    async fn converse(
        change: impl Fn(&mut Options),
        turns: Vec<(&str, Vec<Step>)>,
    ) -> (Vec<Result<String>>, Vec<Value>, bool) {
        let mut steps = vec![];
        for (heard, then) in &turns {
            steps.extend([(CONTEXT, 200, room()), (CONTEXT, 200, room())]);
            steps.push((REHEARSE, 200, json!({"transcript":heard})));
            steps.extend(then.iter().cloned());
        }
        let mut peer = Peer::start(steps).await;
        (peer.options.contextual, peer.options.heart_voice) = (false, true);
        change(&mut peer.options);
        let (mut session, mut results) = (Session::default(), vec![]);
        for _ in &turns {
            results.push(session.utterance(&peer.options, &peer.config, &mut clip()).await);
        }
        let prompting = session.followup() && session.waiting();
        (results, peer.done().await, prompting)
    }
    fn silent() -> Step {
        (SPEAK, 503, Value::Null)
    }
    fn picks(id: usize) -> Step {
        (CHOOSE, 200, json!({"id":id}))
    }
    fn wears() -> Vec<Step> {
        vec![(CONTEXT, 200, room()), (COMMAND, 200, json!({"message":"Changed"}))]
    }
    fn catalogue(names: &[(&str, &str)]) -> impl Fn(&mut Session) {
        let entries: Vec<_> = names
            .iter()
            .map(|(id, name)| Entry { name: (*name).into(), detail: String::new(), action: Action::Wear((*id).into()) })
            .collect();
        move |session| session.dialogue.avatars = Some((Instant::now(), entries.clone()))
    }

    #[tokio::test]
    async fn a_configured_phrase_the_worker_answered_still_runs() {
        for heard in ["Switch to Ember.", "wear Ember, please"] {
            let answer = json!({"text":"Ember is an avatar.","pcm":"AQACAA==","heard":heard});
            let mut steps = vec![(CONTEXT, 200, room()), (CONTEXT, 200, room()), (TURN, 200, answer)];
            steps.extend(wears());
            let peer = Peer::start(steps).await;
            let mut session = Session::default();
            assert_eq!(session.utterance(&peer.options, &peer.config, &mut clip()).await.unwrap(), "Changed");
            // The speech of the dropped answer is not played for the command.
            assert_eq!(session.answer_audio(), None);
            assert_eq!(peer.done().await.pop().unwrap()["avatarId"], EMBER);
        }
    }

    #[tokio::test]
    async fn only_a_whole_phrase_takes_an_answer_back() {
        for heard in
            [json!("Don't wear Ember"), json!("What is it like to wear Ember?"), json!("Wear Ruby"), json!(null)]
        {
            let answer = json!({"text":"wear Ember","pcm":null,"heard":heard});
            let peer = Peer::start(vec![(CONTEXT, 200, room()), (CONTEXT, 200, room()), (TURN, 200, answer)]).await;
            let result = Session::default().utterance(&peer.options, &peer.config, &mut clip()).await;
            assert_eq!(result.unwrap(), "wear Ember");
            peer.done().await;
        }
    }

    #[tokio::test]
    async fn a_phrase_answered_without_a_room_or_game_changes_nothing() {
        let answer = || (TURN, 200, json!({"text":"Sure.","pcm":null,"heard":"switch to Ember"}));
        let peer = Peer::start(vec![(CONTEXT, 409, Value::Null), answer()]).await;
        let result = Session::default().utterance(&peer.options, &peer.config, &mut clip()).await;
        assert_eq!(result.unwrap(), "I need a verified world before I can control the game.");
        peer.done().await;
        let peer = Peer::start(vec![answer()]).await;
        let result = Session::default().without_game(&peer.options, &peer.config, &mut clip()).await;
        assert!(result.unwrap_err().starts_with("VRChat is closed."));
        peer.done().await;
    }

    #[tokio::test]
    async fn a_phrase_that_is_not_allowed_in_the_room_is_refused_and_not_answered() {
        let mut safe = room();
        (safe["restricted"], safe["safeAvatarId"]) = (json!(true), json!(A));
        let answer = json!({"text":"Sure.","pcm":null,"heard":"switch to Ember"});
        let peer = Peer::start(vec![(CONTEXT, 200, safe.clone()), (CONTEXT, 200, safe), (TURN, 200, answer)]).await;
        let result = Session::default().utterance(&peer.options, &peer.config, &mut clip()).await;
        assert_eq!(result, Err(UNAVAILABLE));
        peer.done().await;
    }

    #[tokio::test]
    async fn a_worker_from_before_heard_is_asked_without_it_and_remembered() {
        let answer = || (TURN, 200, json!({"text":"Hi.","pcm":null}));
        let start = || [(CONTEXT, 200, room()), (CONTEXT, 200, room())];
        let mut steps = start().to_vec();
        steps.extend([(TURN, 400, Value::Null), answer()]);
        steps.extend(start());
        steps.push(answer());
        let peer = Peer::start(steps).await;
        for _ in 0..2 {
            let result = Session::default().utterance(&peer.options, &peer.config, &mut clip()).await;
            assert_eq!(result.unwrap(), "Hi.");
        }
        let sent = peer.done().await;
        let asked: Vec<_> = [2, 3, 6].iter().map(|i| sent[*i].get("includeHeard").is_some()).collect();
        assert_eq!(asked, [true, false, false]);
    }

    #[tokio::test]
    async fn what_the_model_picks_runs_only_after_a_yes() {
        let pick = || ("put me in the ember one", vec![picks(4), silent()]);
        let (results, sent, _) = converse(|_| {}, vec![pick(), ("Yes.", wears())]).await;
        assert_eq!(results, [Ok("Did you mean wear Ember? Say yes or cancel.".into()), Ok("Changed".into())]);
        assert_eq!(sent.last().unwrap()["avatarId"], EMBER);
        for no in ["No.", "Never mind", "Cancel"] {
            let (results, ..) = converse(|_| {}, vec![pick(), (no, vec![])]).await;
            assert_eq!(results[1], Ok("Cancelled".into()), "{no}");
        }
        for other in ["Ruby", "confirm close", "yes and join Alex", "wear Ember"] {
            let (results, ..) = converse(|_| {}, vec![pick(), (other, vec![])]).await;
            assert_eq!(results[1], Err("No matching answer. Cancelled."), "{other}");
        }
    }

    #[tokio::test]
    async fn free_wording_without_the_assistant_is_confirmed_too() {
        let quiet = |o: &mut Options| (o.assistant, o.conversation) = (false, false);
        let pick = || ("put me in the ember one", vec![picks(4)]);
        let (results, ..) = converse(quiet, vec![pick(), ("yes", wears())]).await;
        assert_eq!(results[1], Ok("Changed".into()));
        // A new request takes the place of the question.
        let (results, ..) = converse(quiet, vec![pick(), ("wear Ember", wears())]).await;
        assert_eq!(results[1], Ok("Changed".into()));
        // The same words for a room that has become another one confirm nothing.
        let mut other = room();
        other["session"] = json!("other");
        let mut session = Session {
            key: "room".into(),
            dialogue: Dialogue {
                question: Some((Instant::now(), Question::Guess(Action::Wear(EMBER.into())))),
                ..Default::default()
            },
            ..Default::default()
        };
        let mut peer = Peer::start(vec![
            (CONTEXT, 200, other.clone()),
            (CONTEXT, 200, other),
            (REHEARSE, 200, json!({"transcript":"yes"})),
            (CHOOSE, 200, json!({"id":null})),
        ])
        .await;
        quiet(&mut peer.options);
        let result = session.utterance(&peer.options, &peer.config, &mut clip()).await;
        assert_eq!(result, Err(UNRECOGNIZED));
        peer.done().await;
    }

    #[tokio::test]
    async fn a_confirmed_guess_still_obeys_the_safe_avatar_rule() {
        let mut safe = room();
        (safe["restricted"], safe["safeAvatarId"]) = (json!(true), json!(A));
        let steps =
            vec![(CONTEXT, 200, safe.clone()), (CONTEXT, 200, safe), (REHEARSE, 200, json!({"transcript":"yes"}))];
        let peer = Peer::start(steps).await;
        let mut session = Session {
            key: "room".into(),
            dialogue: Dialogue {
                question: Some((Instant::now(), Question::Guess(Action::Wear(EMBER.into())))),
                ..Default::default()
            },
            ..Default::default()
        };
        assert_eq!(session.utterance(&peer.options, &peer.config, &mut clip()).await, Err(UNAVAILABLE));
        peer.done().await;
    }

    #[tokio::test]
    async fn negated_and_compound_commands_reach_no_model_and_change_nothing() {
        for discover in [false, true] {
            for (heard, expected) in [
                ("Don't switch", Refusal::Negated),
                ("Do not wear Ember", Refusal::Negated),
                ("Join Alex. Then close VRChat.", Refusal::Compound),
                ("launch VRChat and tell me who's online", Refusal::Compound),
            ] {
                // With names on, “join” is looked up first, as a name can hold “then”.
                let steps = if discover && heard.starts_with("Join") {
                    vec![("GET /1/accounts/usr_00000000-0000-0000-0000-000000000000/friends", 200, json!([]))]
                } else {
                    vec![]
                };
                let (results, _, prompting) = converse(|o| o.discover_names = discover, vec![(heard, steps)]).await;
                assert_eq!(results, [Ok(expected.message().into())], "{heard}");
                assert!(!prompting);
            }
        }
        // Neither does a question about an action. It is talk.
        let answer = ("POST /v1/answer", 200, json!({"text":"I can't tell."}));
        for heard in ["Can I join Alex later?", "I don't like Mondays"] {
            let (results, ..) = converse(|_| {}, vec![(heard, vec![answer.clone()])]).await;
            assert_eq!(results, [Ok("I can't tell.".into())]);
        }
    }

    /// One clip in the room, with a list of names already loaded.
    async fn named(session: &mut Session, heard: &str, then: Vec<Step>) -> Result<String> {
        let mut steps = vec![(CONTEXT, 200, room()), (CONTEXT, 200, room())];
        steps.push((REHEARSE, 200, json!({"transcript":heard})));
        steps.extend(then);
        let mut peer = Peer::start(steps).await;
        let o = &mut peer.options;
        (o.contextual, o.heart_voice, o.discover_names, o.allow_ai) = (false, true, true, false);
        let result = session.utterance(&peer.options, &peer.config, &mut clip()).await;
        peer.done().await;
        result
    }

    #[tokio::test]
    async fn a_full_name_may_hold_the_words_a_sentence_is_refused_for() {
        let other = "avtr_00000000-0000-0000-0000-000000000002";
        let names = [(EMBER, "Salt and Load"), (other, "Not a Cat")];
        for (heard, runs) in [
            ("wear Salt and Load", true),
            ("wear Not a Cat", true),
            ("wear Salt and load night mode", false),
            ("wear a cat, not salt", false),
        ] {
            let mut session = Session { key: "room".into(), ..Default::default() };
            catalogue(&names)(&mut session);
            let result = named(&mut session, heard, if runs { wears() } else { vec![] }).await.unwrap();
            assert_eq!(result == "Changed", runs, "{heard}: {result}");
        }
    }

    #[tokio::test]
    async fn an_unambiguous_tagged_avatar_needs_no_number() {
        for heard in ["switch to solar ember version two", "wear solar ember v 2"] {
            let mut session = Session { key: "room".into(), ..Default::default() };
            catalogue(&[(EMBER, "［NSFW］ Solar Ember V2"), (A, "Solar Ember V3")])(&mut session);
            assert_eq!(named(&mut session, heard, wears()).await.unwrap(), "Changed");
            assert!(!session.waiting());
        }
        assert!(!complete_avatar("nsfw ember", "safe ember"));
        assert!(!complete_avatar("ember v2", "ember"));
        assert!(!complete_avatar("ember red", "ember"));
    }

    #[tokio::test]
    async fn a_confirmed_pronunciation_survives_restart_and_can_be_forgotten() {
        const GET: &str = "GET /1/accounts/usr_00000000-0000-0000-0000-000000000000/voice-profile?includeMatches=true&includeControls=true";
        const POST: &str = "POST /1/accounts/usr_00000000-0000-0000-0000-000000000000/voice-profile";
        let mut profile = json!({"revision":0,"avatars":{},"presets":{},"phrases":{},"preferences":{},"matches":[]});
        let mut session = Session { key: "room".into(), ..Default::default() };
        for (turn, words) in
            ["switch to mistar", "yeah that's the one", "wear mistar", "forget that"].into_iter().enumerate()
        {
            if turn == 2 {
                session = Session { key: "room".into(), ..Default::default() };
            }
            catalogue(&[(EMBER, "Misstar")])(&mut session);
            let mut steps = vec![
                (CONTEXT, 200, room()),
                (GET, 200, profile.clone()),
                (CONTEXT, 200, room()),
                (REHEARSE, 200, json!({"transcript":words})),
            ];
            if turn == 0 {
                steps.push(silent());
            }
            if turn == 1 || turn == 2 {
                steps.extend(wears());
            }
            if turn == 1 || turn == 3 {
                profile["revision"] = json!(if turn == 1 { 1 } else { 2 });
                profile["matches"] = if turn == 1 {
                    json!([{"phrase":"mistar","avatarId":EMBER,"parameter":null,"confirmations":2}])
                } else {
                    json!([])
                };
                steps.push((POST, 200, profile.clone()));
            }
            let mut peer = Peer::start(steps).await;
            let o = &mut peer.options;
            o.heart_voice = true;
            (o.contextual, o.discover_names, o.allow_ai, o.server_profiles) = (false, true, false, true);
            let result = session.utterance(&peer.options, &peer.config, &mut clip()).await.unwrap();
            assert_eq!(result, ["Did you mean Misstar?", "Changed", "Changed", "Forgot that match."][turn]);
            let bodies = peer.done().await;
            if turn == 1 || turn == 3 {
                assert_eq!(bodies.last().unwrap()["matches"], profile["matches"]);
            }
        }
    }

    #[tokio::test]
    async fn a_version_or_description_settles_the_question_without_a_menu() {
        let mut session = Session { key: "room".into(), ..Default::default() };
        catalogue(&[(EMBER, "Solar V8"), (A, "Solar V3")])(&mut session);
        assert_eq!(named(&mut session, "wear solar", vec![silent()]).await.unwrap(), "Which version?");
        assert_eq!(named(&mut session, "version eight", wears()).await.unwrap(), "Changed");
    }

    #[tokio::test]
    async fn a_name_is_asked_for_again_only_once() {
        let mut session = Session { key: "room".into(), ..Default::default() };
        catalogue(&[(EMBER, "Ruby red"), (A, "Ruby blue")])(&mut session);
        for heard in ["wear", "zebra"] {
            named(&mut session, heard, vec![silent()]).await.unwrap();
            assert!(session.followup() && session.waiting());
        }
        let result = named(&mut session, "giraffe", vec![]).await.unwrap();
        assert!(result.ends_with("Cancelled."), "{result}");
        assert!(!session.followup() && !session.waiting());
        // A request of its own starts over, and its options can be narrowed down and chosen.
        let prompt = named(&mut session, "wear ruby", vec![silent()]).await.unwrap();
        assert!(!prompt.to_lowercase().contains("option"));
        assert_eq!(named(&mut session, "red", wears()).await.unwrap(), "Changed");
    }

    #[tokio::test]
    async fn commands_and_topics_are_offered_to_the_model_at_once() {
        let nothing = (CHOOSE, 200, json!({"id":null}));
        let answer = ("POST /v1/answer", 200, json!({"text":"Maybe."}));
        let (_, sent, _) = converse(|o| o.discover_names = true, vec![("anybody about", vec![nothing, answer])]).await;
        let offered = sent[3]["choices"].as_array().unwrap();
        for (label, _) in suggestions::labels() {
            assert!(offered.iter().any(|choice| choice["phrase"] == label.as_str()));
        }
        assert!(offered.iter().any(|choice| choice["phrase"] == "wear Ember"));
    }

    /// One clip through `resolve` on an avatar with these controls. Nothing is executed.
    async fn control(d: &mut Dialogue, heard: Value, change: impl Fn(&mut Options, &mut Context)) -> Result<Reply> {
        let turn = heard.get("heard").is_some();
        let steps = vec![if turn { (TURN, 200, heard) } else { (REHEARSE, 200, heard) }];
        let mut peer = Peer::start(steps).await;
        let o = &mut peer.options;
        // Without spoken questions the only request is the transcript.
        (o.contextual, o.quick_controls, o.heart_voice) = (turn, true, false);
        let mut ctx: Context = serde_json::from_value(room()).unwrap();
        change(o, &mut ctx);
        (o.assistant, o.conversation) = (turn, turn);
        let result = d.resolve(&peer.options, &peer.config, &ctx, &[1, 0, 2, 0], &[], &[]).await;
        peer.done().await;
        result
    }
    fn dressed() -> Dialogue {
        let make = |key: &str, label: &str, menu: &str| osc::ControlInfo {
            key: key.into(),
            label: label.into(),
            menu: menu.into(),
            kind: "bool".into(),
            aliases: vec![],
            value: json!(true),
            inverted: false,
        };
        let mut remote = remote::Remote::default();
        remote.matches = Some(vec![]);
        Dialogue {
            remote: Some(remote),
            fake_controls: Some(vec![
                make("Hat", "Hat", "Clothes"),
                make("Jacket", "Jacket", "Clothes"),
                make("HandL", "Left", "Hands"),
                make("FootL", "Left", "Feet"),
            ]),
            ..Default::default()
        }
    }
    fn sets(reply: Result<Reply>, key: &str, value: bool) -> bool {
        matches!(reply, Ok(Reply::Run(Action::Parameters(id, values)))
            if id == A && values == Values::from([(key.to_owned(), json!(value))]))
    }
    fn says(text: &str) -> Value {
        json!({"transcript":text})
    }

    #[tokio::test]
    async fn a_certain_control_takes_back_an_answer_and_talk_keeps_it() {
        let answered = |heard: &str| json!({"text":"Nice hat.","pcm":"AQACAA==","heard":heard});
        for heard in ["Take off my hat.", "Hat off.", "Hat"] {
            let mut d = dressed();
            assert!(sets(control(&mut d, answered(heard), |_, _| {}).await, "Hat", false), "{heard}");
            assert!(d.audio.is_none() && !d.answered);
        }
        for heard in ["I like your hat", "Hat off?", "don't take off my hat", "jackit off", "Thank you."] {
            let reply = control(&mut dressed(), answered(heard), |_, _| {}).await;
            assert!(matches!(reply, Ok(Reply::Message(text)) if text == "Nice hat."), "{heard}");
        }
        // Neither the switch being off nor a safe avatar lets it through.
        for restricted in [false, true] {
            let reply = control(&mut dressed(), answered("Hat off."), |o, ctx| {
                (o.quick_controls, ctx.restricted) = (restricted, restricted);
            })
            .await;
            assert!(matches!(reply, Ok(Reply::Message(text)) if text == "Nice hat."));
        }
    }

    #[tokio::test]
    async fn a_similar_control_name_changes_only_after_a_yes_and_is_learned() {
        let mut d = dressed();
        let reply = control(&mut d, says("take off my jackit"), |_, _| {}).await;
        assert!(matches!(reply, Ok(Reply::Message(text)) if text == "Did you want to turn Jacket off?"));
        assert!(d.waiting() && d.followup);
        assert!(sets(control(&mut d, says("Yeah, that's the one."), |_, _| {}).await, "Jacket", false));
        let learned = d.correction.take().unwrap();
        assert_eq!((learned.phrase.as_str(), learned.confirmations), ("jackit", 2));
        d.remote.as_mut().unwrap().matches = Some(vec![learned]);
        assert!(sets(control(&mut d, says("jackit off"), |_, _| {}).await, "Jacket", false));
        assert_eq!(d.last_match.as_ref().unwrap().phrase, "jackit");
        // A no, another avatar and a control that is gone change nothing.
        for case in 0..3 {
            let mut d = dressed();
            control(&mut d, says("take off my jackit"), |_, _| {}).await.unwrap();
            if case == 2 {
                d.fake_controls = Some(vec![]);
            }
            let reply = control(&mut d, says(if case == 0 { "no" } else { "yes" }), |_, ctx| {
                if case == 1 {
                    ctx.avatar_id = Some(EMBER.into());
                }
            })
            .await;
            assert!(matches!(reply, Err(_) | Ok(Reply::Run(Action::Cancel))), "{case}");
            assert!(d.correction.is_none());
        }
    }

    #[tokio::test]
    async fn a_name_in_two_menus_is_asked_about_and_flips_what_it_is_then() {
        let mut d = dressed();
        let reply = control(&mut d, says("toggle left"), |_, _| {}).await;
        assert!(matches!(reply, Ok(Reply::Message(text)) if text == "Which left, hands or feet?"));
        d.fake_controls.as_mut().unwrap()[3].value = json!(false);
        assert!(sets(control(&mut d, says("the feet one"), |_, _| {}).await, "FootL", true));
    }

    #[tokio::test]
    async fn it_is_the_control_that_was_just_changed_on_this_avatar() {
        let mut d = dressed();
        assert!(sets(control(&mut d, says("take off my hat"), |_, _| {}).await, "Hat", false));
        assert!(sets(control(&mut d, says("Turn it back on."), |_, _| {}).await, "Hat", true));
        // Not a state of whatever avatar is worn by then, and not after something else.
        for between in [false, true] {
            let mut d = dressed();
            control(&mut d, says("take off my hat"), |_, _| {}).await.unwrap();
            if between {
                control(&mut d, says("Hello?"), |_, _| {}).await.unwrap();
            }
            let reply = control(&mut d, says("turn it back on"), |_, ctx| {
                if !between {
                    ctx.avatar_id = Some(EMBER.into());
                }
            })
            .await;
            assert!(matches!(reply, Ok(Reply::Message(text)) if text.starts_with("I don't know which")));
        }
    }

    #[tokio::test]
    async fn the_previous_avatar_is_the_one_worn_before_this_one() {
        let mut d = dressed();
        let back = "Go back to my previous avatar.";
        let names = |o: &mut Options, _: &mut Context| o.discover_names = true;
        let reply = control(&mut d, says(back), names).await;
        assert!(matches!(reply, Ok(Reply::Message(text)) if text.starts_with("I haven't seen")));
        for restricted in [false, true] {
            let reply = control(&mut d, says(back), |o, ctx| {
                o.discover_names = true;
                (ctx.avatar_id, ctx.restricted) = (Some(EMBER.into()), restricted);
                ctx.safe_avatar_id = Some(EMBER.into());
            })
            .await;
            if restricted {
                assert!(matches!(reply, Err(UNAVAILABLE)));
            } else {
                assert!(matches!(reply, Ok(Reply::Run(Action::Wear(id))) if id == A));
            }
        }
    }

    #[tokio::test]
    async fn switching_back_needs_a_change_to_take_back() {
        let reply = control(&mut dressed(), says("Switch back."), |_, _| {}).await;
        assert!(matches!(reply, Ok(Reply::Message(text)) if text == "Nothing to undo."));
        let mut peer = Peer::start(vec![(REHEARSE, 200, says("undo"))]).await;
        peer.options.contextual = false;
        let ctx: Context = serde_json::from_value(room()).unwrap();
        let undo = [("undo that".to_owned(), Action::Undo)];
        let reply = dressed().resolve(&peer.options, &peer.config, &ctx, &[1, 0, 2, 0], &undo, &undo).await;
        assert!(matches!(reply, Ok(Reply::Run(Action::Undo))));
        peer.done().await;
    }

    #[tokio::test]
    async fn a_failed_turn_is_not_sent_again() {
        for status in [429, 500, 503] {
            let peer =
                Peer::start(vec![(CONTEXT, 200, room()), (CONTEXT, 200, room()), (TURN, status, Value::Null)]).await;
            assert!(Session::default().utterance(&peer.options, &peer.config, &mut clip()).await.is_err());
            peer.done().await;
        }
    }

    #[tokio::test]
    async fn without_a_verified_world_questions_are_answered_and_commands_refused() {
        for (turn, expected) in [
            (json!({"text":"Alex is online.","pcm":null}), "Alex is online."),
            (json!({"transcript":"Wear Ember"}), "I need a verified world before I can control the game."),
        ] {
            let peer = Peer::start(vec![(CONTEXT, 409, Value::Null), (TURN, 200, turn)]).await;
            assert!(!peer.options.game_control);
            let result = Session::default().utterance(&peer.options, &peer.config, &mut clip()).await;
            assert_eq!(result.unwrap(), expected);
            peer.done().await;
        }
    }

    #[tokio::test]
    async fn a_closed_game_still_answers_questions() {
        let peer = Peer::start(vec![(TURN, 200, json!({"text":"You met Alex.","pcm":null}))]).await;
        let result = Session::default().without_game(&peer.options, &peer.config, &mut clip()).await;
        assert_eq!(result.unwrap(), "You met Alex.");
        peer.done().await;
    }

    #[tokio::test]
    async fn the_reply_to_a_prompt_is_only_transcribed() {
        let prompt = || Session {
            key: "room".into(),
            dialogue: Dialogue { question: Some((Instant::now(), Question::Forget)), ..Default::default() },
            ..Default::default()
        };
        let save = || Session {
            pending: Some(Pending {
                at: Instant::now(),
                name: "night mode".into(),
                preset: Preset { avatar_id: A.into(), values: Values::new() },
            }),
            ..Default::default()
        };
        let heard = || (REHEARSE, 200, json!({"transcript":"Hello"}));
        let peer = Peer::start(vec![(CONTEXT, 200, room()), (CONTEXT, 200, room()), heard()]).await;
        prompt().utterance(&peer.options, &peer.config, &mut clip()).await.unwrap();
        peer.done().await;
        // Losing the room or the game drops the prompt, but its reply is still not a question.
        for mut session in [prompt(), save()] {
            let peer = Peer::start(vec![(CONTEXT, 409, Value::Null), heard()]).await;
            session.utterance(&peer.options, &peer.config, &mut clip()).await.unwrap();
            peer.done().await;
        }
        for mut session in [prompt(), save()] {
            let peer = Peer::start(vec![heard()]).await;
            session.without_game(&peer.options, &peer.config, &mut clip()).await.unwrap();
            peer.done().await;
        }
    }

    #[test]
    fn general_questions_are_not_avatar_or_history_requests() {
        assert!(direct_question("where is norway"));
        assert!(direct_question("why is the sky blue"));
        assert!(!direct_question("where ember"));
        assert!(!direct_question("where is everyone"));
        assert!(!direct_question("what did we do yesterday"));
    }

    #[test]
    fn desktop_mode_is_a_single_launch_override() {
        for phrase in [
            "Hey Claude, launch VRChat in desktop mode.",
            "Could you please start VR Chat in desktop mode?",
            "Open the game without VR",
            "Start VRChat on desktop",
        ] {
            let mode = launch_mode(&plain(phrase)).unwrap();
            assert_eq!(mode, LaunchMode::Desktop);
            assert_eq!(
                game::game_arguments("", "--fps=90", mode == LaunchMode::Desktop, None),
                ["--fps=90", "--no-vr"]
            );
        }
        assert_eq!(launch_mode(&plain("Launch VRChat")), Some(LaunchMode::Configured));
        for phrase in [
            "don't launch VRChat in desktop mode",
            "start VRChat in desktop mode then join",
            "how do I launch VRChat in desktop mode",
            "launch VRChat --profile=4 in desktop mode",
        ] {
            assert_eq!(launch_mode(&plain(phrase)), None);
        }
    }

    #[test]
    fn game_control_requires_an_explicit_request() {
        assert!(launch_request(&plain("Please launch VR Chat.")));
        assert!(launch_request(&plain("Can you start the game?")));
        assert!(close_request(&plain("Quit VRChat, please!")));
        for word in [
            "do not launch vrchat",
            "please don't close the game",
            "confirm close",
            "stop",
            "close my browser",
            "launch vrchat and join Alex",
        ] {
            assert!(!launch_request(&plain(word)) && !close_request(&plain(word)));
        }
        assert_eq!(game::game_arguments("", "--no-vr", false, None), ["--no-vr"]);
    }

    #[test]
    fn matching_keeps_distinct_ids_and_asks_about_similar_names() {
        let first = "avtr_00000000-0000-0000-0000-000000000001";
        let second = "avtr_00000000-0000-0000-0000-000000000002";
        let third = "avtr_00000000-0000-0000-0000-000000000003";
        let entries = avatar_entries(
            &json!([{"avatar":{"id":first,"name":"Ember red"}}]),
            &json!({"favorites":[{"targetId":second,"targetName":"Ember red"},{"targetId":third,"targetName":"Ember blue"}]}),
            &json!([]),
            &json!([{"id":first,"name":"Old"}]),
        );
        assert_eq!(entries.len(), 3);
        assert_eq!(matches(&entries, "ember").len(), 3);
        assert_eq!(matches(&entries, "blue ember")[0].action, Action::Wear(third.into()));
        let mut variants = entries.clone();
        variants[0].name = "Nuc❤".into();
        variants[1].name = "Nuk444".into();
        variants[2].name = "Star Light Deluxe v2".into();
        assert_eq!(matches(&variants, "nuck").len(), 2);
        assert_eq!(matches(&variants, "n u k e").len(), 2);
        let mut ranked = entries.clone();
        for (entry, name) in ranked.iter_mut().zip(["[Safe] Ember V2", "Ember V3", "Ember V4"]) {
            entry.name = name.into();
        }
        assert_eq!(matches(&ranked, "ember version two")[0].action, Action::Wear(first.into()));
        assert_eq!(matches(&ranked, "ember v 3").len(), 1);
        assert!(matches(&ranked, "ember version 9").is_empty());
        assert_eq!(matches(&ranked, "ember").len(), 3);
        assert_eq!(matches(&variants, "starlight")[0].action, Action::Wear(third.into()));
        assert_eq!(matches(&variants, "light star").len(), 1);
        assert_eq!(matches(&entries, "ember red").len(), 2);
        assert_eq!(matches(&entries, "ember blue")[0].action, Action::Wear(third.into()));
        assert_eq!(query("switch my avatar to ember"), Some((Kind::Avatar, "ember")));
        assert_eq!(query("wear"), Some((Kind::Avatar, "")));
        assert_eq!(query(&plain("Where Ember?")), Some((Kind::Avatar, "ember")));
        assert_eq!(query("do not wear ember"), None);
        assert_eq!(number("option two"), Some(1));
        assert_eq!(number("option 99"), None);
    }

    #[test]
    fn friends_only_supply_ids_and_valid_visible_locations() {
        let id = "usr_00000000-0000-0000-0000-000000000001";
        let mut row = json!({"userId":id,"displayName":"Alex","location":"wrld_ab:22~friends(usr_x)"});
        assert_eq!(query("join my friend alex"), Some((Kind::Friend, "alex")));
        assert_eq!(friends(&json!([row]))[0].action, Action::Join(id.into()));
        row["pendingOffline"] = json!(true);
        assert!(destination(&row).is_none());
        row["pendingOffline"] = json!(false);
        for loc in ["private", "offline", "traveling", "wrld_ab:22&bad=1", "file:///etc/passwd"] {
            row["location"] = json!(loc);
            assert!(destination(&row).is_none());
        }
    }
}
