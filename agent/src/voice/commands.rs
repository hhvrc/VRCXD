//! Each inference result indexes the choices for just this clip. All identifiers, parameter
//! values and destinations come from local configuration or the authenticated game's context.
use super::{Options, feedback, osc};
use crate::{
    config::{self, Config},
    platform,
    update::{Auth, request},
};
use base64::Engine as _;
use ring::rand::{SecureRandom, SystemRandom};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{
    collections::{BTreeMap, HashSet},
    time::{Duration, Instant},
};
use tokio::sync::mpsc;

pub(super) mod discovery;
mod guard;
mod quick;
pub(super) mod remote;

type Values = BTreeMap<String, Value>;
type Result<T> = std::result::Result<T, &'static str>;

/// How long a trigger may take to become a clip: 4 seconds until speech starts, 8 of speech, and
/// the chime and opening the microphone before them.
const CLIP_WAIT: Duration = Duration::from_secs(15);

#[derive(Clone, Debug, PartialEq, Default, Deserialize, Serialize)]
#[serde(default, deny_unknown_fields)]
pub(super) struct Profile {
    avatars: BTreeMap<String, String>,
    presets: BTreeMap<String, Preset>,
    phrases: BTreeMap<String, String>,
}
#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Preset {
    avatar_id: String,
    values: Values,
}

pub(super) fn valid_id(id: &str, prefix: &str) -> bool {
    // The original's older user IDs also work in account-specific preset filenames.
    if prefix == "usr_" && id.len() == 10 && id.bytes().all(|b| b.is_ascii_alphanumeric()) {
        return true;
    }
    id.strip_prefix(prefix).is_some_and(|s| {
        s.len() == 36
            && s.bytes().enumerate().all(
                |(i, b)| {
                    if matches!(i, 8 | 13 | 18 | 23) { b == b'-' } else { b.is_ascii_hexdigit() }
                },
            )
    })
}
fn normalized(s: &str) -> String {
    s.split_whitespace().collect::<Vec<_>>().join(" ").to_lowercase()
}
fn valid_name(s: &str) -> bool {
    !s.trim().is_empty() && s.chars().count() <= 64 && !s.chars().any(char::is_control)
}
/// The names `osc` takes. One in folders has slashes, and is longer than a phrase may be.
fn valid_parameter(s: &str) -> bool {
    s.len() <= 256
        && s.split('/').all(|part| !part.trim().is_empty())
        && !s.chars().any(|c| c.is_control() || "*?[]{}".contains(c))
}
fn valid_values(v: &Values) -> bool {
    !v.is_empty()
        && v.len() <= 64
        && v.iter().all(|(name, value)| {
            valid_parameter(name)
                && (value.is_boolean()
                    || value.as_u64().is_some_and(|x| x <= 255)
                    || value.is_f64() && value.as_f64().is_some_and(|x| (-1.0..=1.0).contains(&x)))
        })
}
/// The worker's fillers, `_FILLERS` in `voice/vrcxd_voice/matcher.py`, which it trims from both ends
/// of what was said. Keep the two lists the same.
const FILLERS: [&[&str]; 12] = [
    &["vær", "så", "snill"],
    &["er", "du", "snill"],
    &["please"],
    &["okay"],
    &["ok"],
    &["hey"],
    &["hei"],
    &["takk"],
    &["thanks"],
    &["um"],
    &["uh"],
    &["eh"],
];
/// What Whisper is known to write for silence and noise, in English and Norwegian. A correction
/// made of one would run its command whenever the microphone opens on nothing.
const NOISE: [&str; 16] = [
    "you",
    "bye",
    "bye bye",
    "the end",
    "thank you",
    "thank you very much",
    "thank you for watching",
    "thanks for watching",
    "subtitles by the amara org community",
    "ha det",
    "ha det bra",
    "takk for meg",
    "takk for at du så på",
    "takk for at dere så på",
    "teksting av nicolai winther",
    "undertekster av ai media",
];
/// The words of a phrase as the worker's `normalize` reads them, and whether that is certain. The
/// worker uses NFKC and case folding, which the agent has no tables for. So only what needs none is
/// certain: ASCII, the Latin-1 letters (æ, ø, å), their full-width forms, and common punctuation.
fn spoken(s: &str) -> (Vec<String>, bool) {
    let (mut text, mut exact) = (String::new(), true);
    for c in s.chars() {
        let c = match c {
            '\u{ff01}'..='\u{ff5e}' => char::from_u32(c as u32 - 0xfee0).unwrap_or(c),
            _ => c,
        };
        match c {
            // The worker drops these, so "don't" is one word.
            '\'' | '’' | 'ʼ' | '`' => {}
            'ß' => text.push_str("ss"),
            'À'..='ÿ' if c != '×' && c != '÷' => text.extend(c.to_lowercase()),
            _ if c.is_ascii_alphanumeric() => text.push(c.to_ascii_lowercase()),
            _ if c.is_ascii() || c.is_whitespace() || "“”‘‚„«»‹›–—…¿¡".contains(c) => {
                text.push(' ')
            }
            _ => {
                exact = false;
                if c.is_alphanumeric() {
                    text.extend(c.to_lowercase());
                } else {
                    text.push(' ');
                }
            }
        }
    }
    (text.split_whitespace().map(str::to_owned).collect(), exact)
}
/// As the worker's `_without_fillers`.
fn without_fillers(mut words: &[String]) -> &[String] {
    loop {
        let before = words.len();
        for filler in FILLERS {
            let n = filler.len();
            if words.len() >= n && words[..n].iter().eq(filler) {
                words = &words[n..];
            } else if words.len() >= n && words[words.len() - n..].iter().eq(filler) {
                words = &words[..words.len() - n];
            }
        }
        if words.len() == before {
            return words;
        }
    }
}
#[derive(Clone, PartialEq, Debug)]
enum Action {
    Wear(String),
    Join(String),
    PrivateWorld(String),
    Home(Option<String>),
    Toggle(String, Option<bool>),
    Level(String, u8),
    Control(osc::Control),
    Load(String),
    Save(String),
    Server(&'static str),
    Undo,
    Confirm,
    Cancel,
}

impl Profile {
    // Remember the destination too. Reusing an alias for another avatar must not transfer corrections.
    pub(super) fn teachable(&self) -> Vec<(String, String)> {
        self.choices()
            .into_iter()
            .filter_map(|(phrase, action)| {
                let destination = match action {
                    Action::Wear(id) => id,
                    Action::Load(name) => self.presets[&name].avatar_id.clone(),
                    Action::Server(command) => command.to_owned(),
                    _ => return None,
                };
                Some((phrase, destination))
            })
            .collect()
    }

    pub(super) fn learn(&mut self, heard: &str, target: &str, destination: &str) -> Result<()> {
        if !self.teachable().iter().any(|(phrase, id)| phrase == target && id == destination) {
            return Err("The original command has changed.");
        }
        let (said, exact) = spoken(heard);
        if !valid_name(heard) || !exact || self.vocabulary().len() >= 256 {
            return Err("Use a short phrase with plain letters or numbers and leave space in the command list.");
        }
        let core = without_fillers(&said);
        let phrase = |words: &[String]| words.join(" ");
        if core.concat().chars().count() < 3 || NOISE.contains(&&*phrase(&said)) || NOISE.contains(&&*phrase(core)) {
            return Err("That is what silence or a polite word is often heard as. No correction saved.");
        }
        for (existing, action) in self.vocabulary() {
            let (words, _) = spoken(&existing);
            let command = without_fillers(&words);
            // The worker tries what was said as it is, then without fillers, then without spaces.
            let same = said.concat() == words.concat() || core.concat() == command.concat();
            // Cancel, confirm, undo and save are never part of a correction, whatever is said around
            // them: a correction is matched before the worker trims anything.
            let guarded = matches!(action, Action::Undo | Action::Confirm | Action::Cancel | Action::Save(_));
            let within = guarded && !command.is_empty() && said.windows(command.len()).any(|part| part == command);
            if same || within {
                return Err("That phrase already matches a command. No correction saved.");
            }
        }
        self.phrases.insert(heard.to_owned(), target.to_owned());
        Ok(())
    }

    pub(super) fn validate(&self) -> Result<()> {
        if !self.avatars.iter().all(|(k, v)| valid_name(k) && valid_id(v, "avtr_"))
            || !self
                .presets
                .iter()
                .all(|(k, v)| valid_name(k) && valid_id(&v.avatar_id, "avtr_") && valid_values(&v.values))
        {
            return Err("Invalid avatar shortcut or outfit preset.");
        }
        let choices = self.choices();
        if self.phrases.iter().any(|(k, v)| !choices.iter().any(|(phrase, _)| phrase == v) || !valid_name(k)) {
            return Err("Voice phrases must point to a built-in or configured phrase.");
        }
        let mut names = HashSet::new();
        if choices.len() + self.phrases.len() > 256
            || choices.iter().map(|x| &x.0).chain(self.phrases.keys()).any(|k| !names.insert(normalized(k)))
        {
            return Err("Too many or ambiguous voice phrases.");
        }
        Ok(())
    }
    fn choices(&self) -> Vec<(String, Action)> {
        let mut list = vec![
            ("who joined".into(), Action::Server("whoJoined")),
            ("do not disturb".into(), Action::Server("dndOn")),
            ("turn off do not disturb".into(), Action::Server("dndOff")),
            ("undo that".into(), Action::Undo),
            ("confirm save".into(), Action::Confirm),
            ("cancel".into(), Action::Cancel),
        ];
        for (name, id) in &self.avatars {
            list.push((format!("wear {name}"), Action::Wear(id.clone())));
        }
        for name in self.presets.keys() {
            list.push((format!("load {name}"), Action::Load(name.clone())));
            list.push((format!("save as {name}"), Action::Save(name.clone())));
        }
        list
    }
    fn vocabulary(&self) -> Vec<(String, Action)> {
        let mut list = self.choices();
        for (spoken, target) in &self.phrases {
            if let Some((_, action)) = list.iter().find(|(s, _)| s == target) {
                list.push((spoken.clone(), action.clone()));
            }
        }
        list
    }
}

#[derive(Deserialize, Clone, PartialEq)]
#[serde(rename_all = "camelCase")]
struct Context {
    account_id: String,
    session: String,
    avatar_id: Option<String>,
    safe_avatar_id: Option<String>,
    restricted: bool,
}
impl Context {
    fn allows(&self, id: &str) -> bool {
        valid_id(id, "avtr_") && (!self.restricted || self.safe_avatar_id.as_deref() == Some(id))
    }
}
fn route(c: &Config, endpoint: &str) -> Result<String> {
    if c.client_id.is_empty() || matches!(c.client_id.as_str(), "." | "..") || c.client_id.contains(['/', '\\']) {
        return Err("Invalid PC ID.");
    }
    let encoded: String = url::form_urlencoded::byte_serialize(c.client_id.as_bytes()).collect();
    Ok(format!("1/voice/{}/{endpoint}", encoded.replace('+', "%20")))
}
const WAITING_FOR_WORLD: &str = "Waiting for VRCXD to verify the current world.";
async fn avatar_info(o: &Options, ctx: Option<&Context>) -> Option<Value> {
    let ctx = ctx?;
    if !o.share_avatar {
        return None;
    }
    let (id, mut data) = osc::live_avatar().await?;
    if ctx.avatar_id.as_ref() != Some(&id) {
        return None;
    }
    if ctx.restricted || !o.quick_controls {
        data["toggleLabels"] = json!([]);
    }
    data["switchEnabled"] = json!(o.discover_names && !ctx.restricted);
    Some(data)
}

async fn context(c: &Config) -> Result<Context> {
    let bytes = request(&c.server_address, &route(c, "context")?, Auth::Server(&c.bearer_token), None, 8192)
        .await
        .map_err(|e| match crate::update::response_status(&e) {
            Some(409) => WAITING_FOR_WORLD,
            Some(401 | 403) => "Check the PC's VRCXD connection credentials.",
            _ => "Could not reach the VRCXD voice service.",
        })?;
    let mut ctx: Context = serde_json::from_slice(&bytes).map_err(|_| "Invalid voice context.")?;
    if ctx.session.is_empty() || !valid_id(&ctx.account_id, "usr_") {
        return Err("Unknown voice account.");
    }
    // A profile update can lag the avatar already loaded by the only running game.
    // The account, session and safety policy always come from the server.
    if !cfg!(test)
        && let Some((id, _)) = osc::live_avatar().await
    {
        ctx.avatar_id = Some(id);
    }
    Ok(ctx)
}
fn command_id() -> Result<String> {
    let mut data = [0_u8; 16];
    SystemRandom::new().fill(&mut data).map_err(|_| "Cannot identify command.")?;
    data[6] = data[6] & 0x0f | 0x40;
    data[8] = data[8] & 0x3f | 0x80;
    let raw = format!("{:032x}", u128::from_be_bytes(data));
    Ok(format!("{}-{}-{}-{}-{}", &raw[..8], &raw[8..12], &raw[12..16], &raw[16..20], &raw[20..]))
}
/// Why a command has no result, and whether the server is known to be done with it. One that got
/// no answer may still be carried out.
struct Failure {
    reason: &'static str,
    settled: bool,
}
impl From<&'static str> for Failure {
    fn from(reason: &'static str) -> Self {
        Self { reason, settled: true }
    }
}
impl From<Failure> for &'static str {
    fn from(failure: Failure) -> Self {
        failure.reason
    }
}
/// Whether `request` failed with the server's own answer. A proxy that gave up waiting (504, and
/// 408) says nothing about what the server does.
fn answered(error: &str) -> bool {
    crate::update::response_status(error).is_some_and(|status| status >= 400 && !matches!(status, 408 | 504))
}
async fn execute(c: &Config, ctx: &Context, action: &str, id: Option<&str>) -> std::result::Result<String, Failure> {
    if id.is_some_and(|x| !ctx.allows(x)) {
        return Err("That avatar is unavailable in this room.".into());
    }
    let body = json!({"accountId":ctx.account_id,"session":ctx.session,"action":action,"avatarId":id,"commandId":command_id()?});
    let bytes =
        request(&c.server_address, &route(c, "command")?, Auth::Server(&c.bearer_token), Some(&body.to_string()), 8192)
            .await
            .map_err(|e| Failure { reason: "Command failed or could not be confirmed.", settled: answered(&e) })?;
    #[derive(Deserialize)]
    struct Reply {
        message: String,
    }
    serde_json::from_slice::<Reply>(&bytes)
        .map(|reply| reply.message)
        .map_err(|_| Failure { reason: "Unrecognized response.", settled: false })
}
const UNRECOGNIZED: &str = "Didn't recognize a command.";
fn choose<T: Clone>(bytes: &[u8], list: &[(String, T)]) -> Result<T> {
    #[derive(Deserialize)]
    #[serde(deny_unknown_fields)]
    struct Choice {
        id: Option<usize>,
    }
    serde_json::from_slice::<Choice>(bytes)
        .ok()
        .and_then(|v| v.id)
        .and_then(|i| list.get(i))
        .map(|(_, action)| action.clone())
        .ok_or(UNRECOGNIZED)
}
/// The choice the worker hears in the clip. It does not say how it found it, so with `allow_ai` the
/// result can be a guess and must not run before it is confirmed.
async fn infer<T: Clone>(o: &Options, pcm: &[u8], choices: &[(String, T)], allow_ai: bool) -> Result<T> {
    if pcm.is_empty() || pcm.len() > 256000 || !pcm.len().is_multiple_of(2) {
        return Err("Invalid audio length.");
    }
    let phrases: Vec<_> =
        choices.iter().enumerate().map(|(id, (phrase, _))| json!({"id":id,"phrase":phrase})).collect();
    let body = json!({
        "audio": base64::engine::general_purpose::STANDARD.encode(pcm),
        "choices": phrases,
        "language": if o.language.is_empty() { "auto" } else { &o.language },
        "allowAi": allow_ai
    });
    let bytes = request(&o.worker, "v1/command", Auth::Voice(&o.token), Some(&body.to_string()), 1024)
        .await
        .map_err(|_| "Speech service unavailable.")?;
    choose(&bytes, choices)
}

/// The last change, noted before it is sent: the request can be dropped or time out and still be
/// carried out. It is therefore only undone while its avatar is seen to be worn.
#[derive(Clone, Debug, PartialEq)]
enum Undo {
    Avatar { from: String, worn: String },
    Outfit(Preset),
}
struct Pending {
    at: Instant,
    name: String,
    preset: Preset,
}
#[derive(Default)]
pub(super) struct Session {
    key: String,
    undo: Option<Undo>,
    pending: Option<Pending>,
    dialogue: discovery::Dialogue,
    last_instance: Option<Instant>,
}
impl Session {
    pub(super) async fn continuation(&self, o: &Options, c: &Config, pcm: &[u8]) -> Result<Option<super::turn::Turn>> {
        let ctx = match context(c).await {
            Ok(ctx) if ctx.session == self.key && o.accounts.contains_key(&ctx.account_id) => Some(ctx),
            Err(WAITING_FOR_WORLD) if self.key.is_empty() => None,
            _ => return Err("Game changed. Follow-up closed."),
        };
        super::turn::ask(o, pcm, avatar_info(o, ctx.as_ref()).await, true).await
    }
    pub(super) fn cancel_pending(&mut self) {
        self.dialogue.clear();
        self.pending = None;
    }

    fn bind_profile(&mut self, current: Option<remote::Remote>) {
        // A confirmation must never overwrite another PC's newer outfit or revive a deleted preset.
        if self.dialogue.remote != current {
            self.cancel_pending();
            self.dialogue.remote = current;
        }
    }

    fn bind(&mut self, ctx: &Context) {
        if self.key != ctx.session {
            *self = Self { key: ctx.session.clone(), ..Default::default() };
        }
        // An avatar chosen elsewhere since then ends the undo, also when the voiced one is put on
        // again later. The one worn before is no such choice: the change may still be on its way.
        let unrelated = ctx.avatar_id.as_ref().is_some_and(|now| match &self.undo {
            Some(Undo::Avatar { from, worn }) => now != from && now != worn,
            Some(Undo::Outfit(old)) => *now != old.avatar_id,
            None => false,
        });
        if unrelated {
            self.undo = None;
        }
    }
    pub(super) async fn utterance(
        &mut self,
        o: &Options,
        c: &Config,
        audio: &mut mpsc::Receiver<Vec<u8>>,
    ) -> Result<String> {
        let (ctx, p, pcm) = loop {
            let ctx = match context(c).await {
                Err(WAITING_FOR_WORLD) if discovery::answers_without_room(o) => {
                    // No room means no pending confirmation or action, even if the world becomes
                    // available while this clip is being transcribed.
                    return self.without_room(o, audio).await;
                }
                result => result?,
            };
            self.bind(&ctx);
            let p = o.accounts.get(&ctx.account_id).ok_or("Voice is off for this account.")?;
            self.bind_profile(if o.server_profiles {
                Some(remote::Remote::get(c, &ctx.account_id).await?)
            } else {
                None
            });
            let p = self.dialogue.remote.as_ref().map_or(p, |r| &r.profile).clone();
            let pcm =
                tokio::time::timeout(CLIP_WAIT, audio.recv()).await.ok().flatten().ok_or("No speech detected.")?;
            // Silence can leave a trigger without a clip. Bind a new trigger to its own session.
            if !pcm.is_empty() {
                break (ctx, p, pcm);
            }
        };
        if context(c).await? != ctx {
            return Err("Game or avatar changed. Try again.");
        }
        let p = &p;
        feedback("Recognizing…");
        let mut choices = p.vocabulary();
        let confirming = self.pending.as_ref().is_some_and(|v| v.at.elapsed() < Duration::from_secs(30));
        choices.retain(|(_, a)| match a {
            Action::Confirm => confirming,
            Action::Undo => self.undo.is_some(),
            Action::Wear(id) => ctx.allows(id),
            Action::Load(name) => ctx.allows(&p.presets[name].avatar_id),
            Action::Save(name) => ctx.avatar_id.as_ref() == Some(&p.presets[name].avatar_id),
            _ => true,
        });
        // Free wording is heard first, so that what a model picks can be told from what was said.
        if (o.allow_ai || o.game_control || o.discover_names || o.quick_controls) && !confirming {
            return match self.dialogue.resolve(o, c, &ctx, &pcm, &p.vocabulary(), &choices).await? {
                discovery::Reply::Message(text) => Ok(text),
                discovery::Reply::Run(action) => {
                    let result = self.act(c, &ctx, p, action.clone()).await?;
                    self.dialogue.save_correction(c, &ctx).await;
                    self.dialogue.learn(c, &ctx, &action).await;
                    Ok(result)
                }
            };
        }
        let action = infer(o, &pcm, &choices, false).await?;
        self.act(c, &ctx, p, action).await
    }
    async fn act(&mut self, c: &Config, ctx: &Context, p: &Profile, action: Action) -> Result<String> {
        if action == Action::Cancel {
            self.pending = None;
            return Ok("Cancelled".into());
        }
        if context(c).await? != *ctx {
            return Err("Game or avatar changed. Try again.");
        }
        let pending = self.pending.take();
        match action {
            Action::Cancel => unreachable!(),
            Action::Server(command) => Ok(execute(c, ctx, command, None).await?),
            Action::Wear(id) => self.wear(c, ctx, &id).await,
            Action::PrivateWorld(_) | Action::Home(_) => {
                if self.last_instance.is_some_and(|at| at.elapsed() < Duration::from_secs(10)) {
                    return Err("Check the previous instance first.");
                }
                self.last_instance = Some(Instant::now());
                if let Action::Home(group) = action {
                    quick::home(c, ctx, group).await
                } else if let Action::PrivateWorld(id) = action {
                    quick::open(c, ctx, &id, quick::Access::Invite).await
                } else {
                    unreachable!()
                }
            }
            Action::Control(control) => {
                osc::send_control(ctx.avatar_id.as_deref().ok_or("No avatar loaded.")?, control).await
            }
            Action::Level(name, level) => {
                if ctx.restricted || level > 100 {
                    return Err("Direct sliders are disabled in safe avatar mode.");
                }
                let avatar = ctx.avatar_id.clone().ok_or("No avatar loaded.")?;
                let (key, before) = osc::slider_value(&avatar, &name).await?;
                let mut preset = Preset { avatar_id: avatar, values: Values::from([(key.clone(), before)]) };
                still_worn(c, ctx, &preset).await?;
                self.undo = Some(Undo::Outfit(preset.clone()));
                preset.values.insert(key, json!(f64::from(level) / 100.0));
                apply(&preset).await?;
                Ok(format!("{name} set to {level} percent."))
            }
            Action::Toggle(name, desired) => {
                if ctx.restricted {
                    return Err("Direct toggles are disabled in safe avatar mode.");
                }
                let avatar = ctx.avatar_id.clone().ok_or("No avatar loaded.")?;
                let (key, before) = osc::toggle_value(&avatar, &name).await?;
                let mut preset = Preset { avatar_id: avatar, values: Values::from([(key.clone(), json!(before))]) };
                still_worn(c, ctx, &preset).await?;
                let after = desired.unwrap_or(!before);
                if after == before {
                    return Ok("That switch is already in the requested state.".into());
                }
                self.undo = Some(Undo::Outfit(preset.clone()));
                preset.values.insert(key, json!(after));
                apply(&preset).await?;
                Ok(format!("{} switch {}.", osc::label(&name), if after { "on" } else { "off" }))
            }
            Action::Join(id) => discovery::join(c, ctx, &id).await,
            Action::Confirm => {
                let pending = pending
                    .filter(|v| {
                        v.at.elapsed() < Duration::from_secs(30) && ctx.avatar_id.as_ref() == Some(&v.preset.avatar_id)
                    })
                    .ok_or("No pending save.")?;
                if let Some(remote) = &mut self.dialogue.remote {
                    remote.profile.presets.insert(pending.name, pending.preset);
                    remote.save(c, &ctx.account_id).await?;
                    return Ok("Outfit saved".into());
                }
                let mut presets = stored(&ctx.account_id)?;
                presets.insert(pending.name, pending.preset);
                config::save_json_atomic(&preset_path(&ctx.account_id), &presets)
                    .map_err(|_| "Unable to save outfit.")?;
                Ok("Outfit saved".into())
            }
            // Kept until it is known to have worked, so a failed or interrupted undo can be asked for again.
            Action::Undo => match self.undo.clone().ok_or("Nothing to undo.")? {
                Undo::Avatar { from, worn } => {
                    if ctx.avatar_id.as_ref() != Some(&worn) {
                        return Err("The last avatar change is not in effect. Nothing undone.");
                    }
                    let message = execute(c, ctx, "wear", Some(&from)).await?;
                    self.undo = None;
                    Ok(message)
                }
                Undo::Outfit(old) => {
                    if ctx.avatar_id.as_ref() != Some(&old.avatar_id) {
                        return Err("Avatar changed.");
                    }
                    still_worn(c, ctx, &old).await?;
                    apply(&old).await?;
                    self.undo = None;
                    Ok("Outfit restored".into())
                }
            },
            Action::Save(name) => {
                let preset = &p.presets[&name];
                if ctx.avatar_id.as_ref() != Some(&preset.avatar_id) {
                    return Err("Wear this preset's avatar first.");
                }
                let values = read(preset).await?;
                self.pending = Some(Pending {
                    at: Instant::now(),
                    name: name.clone(),
                    preset: Preset { avatar_id: preset.avatar_id.clone(), values },
                });
                Ok(format!("Replace {name}? Say confirm save within 30 seconds."))
            }
            Action::Load(name) => {
                let preset = resolve(
                    p,
                    &name,
                    if self.dialogue.remote.is_some() { BTreeMap::new() } else { stored(&ctx.account_id)? },
                )?;
                let switched = ctx.avatar_id.as_ref() != Some(&preset.avatar_id);
                if switched {
                    self.wear(c, ctx, &preset.avatar_id).await?;
                    feedback("Waiting for the avatar…");
                }
                let before = tokio::time::timeout(Duration::from_secs(10), async {
                    loop {
                        match read(&preset).await {
                            Ok(values) => break Ok(values),
                            Err(e) if !switched => break Err(e),
                            Err(_) => tokio::time::sleep(Duration::from_millis(500)).await,
                        }
                    }
                })
                .await
                .map_err(|_| "Avatar did not become ready.")??;
                still_worn(c, ctx, &preset).await?;
                if !switched {
                    self.undo = Some(Undo::Outfit(Preset { avatar_id: preset.avatar_id.clone(), values: before }));
                }
                apply(&preset).await?;
                Ok(format!("Sent outfit {name}"))
            }
        }
    }
    async fn wear(&mut self, c: &Config, ctx: &Context, id: &str) -> Result<String> {
        if ctx.avatar_id.as_deref() == Some(id) {
            return Ok("Already wearing that avatar.".into());
        }
        let change = ctx.avatar_id.clone().map(|from| Undo::Avatar { from, worn: id.to_owned() });
        let earlier = std::mem::replace(&mut self.undo, change);
        let failure = match execute(c, ctx, "wear", Some(id)).await {
            Ok(message) => return Ok(message),
            Err(failure) => failure,
        };
        // A change that did not happen leaves the one before it to be undone. The server can also
        // fail after VRChat took the avatar, so it is asked what is worn.
        if failure.settled && context(c).await.is_ok_and(|now| now == *ctx) {
            self.undo = earlier;
        }
        Err(failure.reason)
    }
}
fn preset_path(account: &str) -> std::path::PathBuf {
    platform::data_dir().join(format!("outfits-{account}.json"))
}
fn stored(account: &str) -> Result<BTreeMap<String, Preset>> {
    let path = preset_path(account);
    if !path.exists() {
        return Ok(BTreeMap::new());
    }
    config::load_json(&path).ok_or("Cannot read saved outfits.")
}
fn resolve(p: &Profile, name: &str, mut saved: BTreeMap<String, Preset>) -> Result<Preset> {
    let base = &p.presets[name];
    let preset = saved.remove(name).unwrap_or_else(|| base.clone());
    if preset.avatar_id != base.avatar_id
        || !preset.values.keys().eq(base.values.keys())
        || !valid_values(&preset.values)
    {
        return Err("Saved outfit differs from the configured controls.");
    }
    Ok(preset)
}
async fn read(p: &Preset) -> Result<Values> {
    let names: Vec<_> = p.values.keys().cloned().collect();
    let values = osc::read(&p.avatar_id, &names).await.map_err(|_| "Check OSC, avatar and outfit controls.")?;
    if !values.keys().eq(p.values.keys()) || !valid_values(&values) {
        return Err("Incomplete outfit values.");
    }
    Ok(values)
}
async fn still_worn(c: &Config, ctx: &Context, p: &Preset) -> Result<()> {
    let now = context(c).await?;
    if now.session != ctx.session
        || now.account_id != ctx.account_id
        || now.avatar_id.as_ref() != Some(&p.avatar_id)
        || !now.allows(&p.avatar_id)
    {
        return Err("Game, avatar or safety rule changed.");
    }
    Ok(())
}
async fn apply(p: &Preset) -> Result<()> {
    osc::apply(&p.avatar_id, &p.values).await.map_err(|_| "Outfit could not be confirmed. Check OSC.")
}

pub(super) async fn shortcut(o: &Options, c: &Config, phrase: &str, confirm: bool) -> Result<String> {
    let ctx = context(c).await?;
    let p = o.accounts.get(&ctx.account_id).ok_or("Configure the current account in voice.json.")?;
    let remote = if o.server_profiles { Some(remote::Remote::get(c, &ctx.account_id).await?) } else { None };
    let p = remote.as_ref().map_or(p, |r| &r.profile);
    let action = p
        .vocabulary()
        .into_iter()
        .find(|(name, _)| normalized(name) == normalized(phrase))
        .ok_or("Unknown shortcut.")?
        .1;
    let save = matches!(action, Action::Save(_));
    if save && !confirm {
        return Err("Use --confirm to overwrite an outfit.");
    }
    if matches!(action, Action::Undo | Action::Cancel | Action::Confirm) {
        return Err("That command needs an active voice session.");
    }
    let mut session = Session::default();
    session.dialogue.remote = remote.clone();
    let result = session.act(c, &ctx, p, action).await?;
    if save { session.act(c, &ctx, p, Action::Confirm).await } else { Ok(result) }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::{Arc, Mutex};
    use tokio::io::{AsyncReadExt, AsyncWriteExt};

    const A: &str = "avtr_00000000-0000-0000-0000-00000000000a";
    const B: &str = "avtr_00000000-0000-0000-0000-00000000000b";
    const C: &str = "avtr_00000000-0000-0000-0000-00000000000c";

    #[test]
    fn cancelling_a_pending_save_preserves_the_previous_undo() {
        let mut session = Session {
            undo: Some(Undo::Avatar { from: A.into(), worn: B.into() }),
            pending: Some(Pending {
                at: Instant::now(),
                name: "sample".into(),
                preset: Preset { avatar_id: B.into(), values: Values::new() },
            }),
            ..Default::default()
        };
        session.cancel_pending();
        assert!(session.pending.is_none());
        assert!(session.undo.is_some());
    }

    #[test]
    fn another_pc_editing_the_profile_invalidates_a_pending_save() {
        let mut session = Session::default();
        let mut profile = remote::Remote::default();
        session.bind_profile(Some(profile.clone()));
        session.pending = Some(Pending {
            at: Instant::now(),
            name: "day".into(),
            preset: Preset { avatar_id: B.into(), values: Values::new() },
        });
        session.bind_profile(Some(profile.clone()));
        assert!(session.pending.is_some());
        profile.profile.avatars.insert("other".into(), A.into());
        session.bind_profile(Some(profile));
        assert!(session.pending.is_none());
    }

    /// What the fake server does with the next command.
    #[derive(Clone, Copy)]
    enum Does {
        Wears,
        Answers(u16),
        /// Changes the avatar, then fails.
        WearsAndAnswers(u16),
        Hangs,
    }
    struct State {
        avatar: String,
        does: Does,
        commands: Vec<String>,
    }
    /// The context and command endpoints on loopback, with the avatar the account wears.
    struct Server {
        config: Config,
        state: Arc<Mutex<State>>,
        received: Arc<tokio::sync::Notify>,
    }
    impl Server {
        async fn start() -> Self {
            let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
            let config = Config {
                client_id: "pc".into(),
                server_address: format!("http://{}", listener.local_addr().unwrap()),
                bearer_token: "server-only".into(),
                ..Default::default()
            };
            let state = Arc::new(Mutex::new(State { avatar: A.into(), does: Does::Wears, commands: vec![] }));
            let received = Arc::new(tokio::sync::Notify::new());
            let (shared, notify) = (state.clone(), received.clone());
            tokio::spawn(async move {
                while let Ok((mut socket, _)) = listener.accept().await {
                    let (shared, notify) = (shared.clone(), notify.clone());
                    tokio::spawn(async move {
                        let text = Self::request(&mut socket).await;
                        let (status, body) = if text.starts_with("GET /1/voice/pc/context ") {
                            (200, context_json(&shared.lock().unwrap().avatar))
                        } else {
                            let sent: Value = serde_json::from_str(text.split_once("\r\n\r\n").unwrap().1).unwrap();
                            assert_eq!(sent["action"], "wear");
                            let id = sent["avatarId"].as_str().unwrap().to_owned();
                            let does = {
                                let mut state = shared.lock().unwrap();
                                state.commands.push(id.clone());
                                if matches!(state.does, Does::Wears | Does::WearsAndAnswers(_)) {
                                    state.avatar = id;
                                }
                                state.does
                            };
                            match does {
                                Does::Wears => (200, json!({"message":"Changed"})),
                                Does::Answers(status) | Does::WearsAndAnswers(status) => (status, json!({})),
                                Does::Hangs => {
                                    notify.notify_one();
                                    // Held open until the agent gives up on it.
                                    let _ = socket.read(&mut [0; 1]).await;
                                    return;
                                }
                            }
                        };
                        let body = body.to_string();
                        let answer = format!(
                            "HTTP/1.1 {status} X\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                            body.len()
                        );
                        socket.write_all(answer.as_bytes()).await.unwrap();
                    });
                }
            });
            Self { config, state, received }
        }
        async fn request(socket: &mut tokio::net::TcpStream) -> String {
            let mut bytes = Vec::new();
            loop {
                assert!(socket.read_buf(&mut bytes).await.unwrap() > 0);
                let text = String::from_utf8_lossy(&bytes);
                if let Some((head, body)) = text.split_once("\r\n\r\n") {
                    let length = head.lines().find_map(|l| l.strip_prefix("Content-Length: "));
                    if body.len() >= length.map_or(0, |n| n.parse().unwrap()) {
                        return text.into_owned();
                    }
                }
            }
        }
        fn does(&self, does: Does) {
            self.state.lock().unwrap().does = does;
        }
        /// The avatar changes without a voice command.
        fn wears(&self, id: &str) {
            self.state.lock().unwrap().avatar = id.into();
        }
        fn worn(&self) -> String {
            self.state.lock().unwrap().avatar.clone()
        }
        fn commands(&self) -> usize {
            self.state.lock().unwrap().commands.len()
        }
        /// A command as `utterance` runs it once the speech is recognized.
        async fn say(&self, session: &mut Session, action: Action) -> Result<String> {
            let ctx = context(&self.config).await?;
            session.bind(&ctx);
            session.act(&self.config, &ctx, &Profile::default(), action).await
        }
        async fn wear(&self, session: &mut Session, id: &str) -> Result<String> {
            self.say(session, Action::Wear(id.into())).await
        }
        /// Drops the command once the server has it, as a timeout or a cancel does.
        async fn interrupt(&self, session: &mut Session, action: Action) {
            self.does(Does::Hangs);
            tokio::select! {
                result = self.say(session, action) => panic!("{result:?}"),
                () = self.received.notified() => {}
            }
            self.does(Does::Wears);
        }
    }
    fn context_json(avatar: &str) -> Value {
        json!({
            "accountId": "usr_00000000-0000-0000-0000-000000000000",
            "session": "room", "avatarId": avatar, "restricted": false,
        })
    }

    #[tokio::test]
    async fn a_wear_dropped_after_sending_is_undone_to_the_avatar_before_it() {
        let (server, mut session) = (Server::start().await, Session::default());
        server.wear(&mut session, B).await.unwrap();
        server.interrupt(&mut session, Action::Wear(C.into())).await;
        // Until it is seen to have happened, neither it nor the change before it is undone.
        let sent = server.commands();
        assert!(server.say(&mut session, Action::Undo).await.is_err());
        assert_eq!((server.commands(), server.worn().as_str()), (sent, B));
        // The server carried it out all the same.
        server.wears(C);
        server.say(&mut session, Action::Undo).await.unwrap();
        assert_eq!(server.worn(), B);
        assert_eq!(server.say(&mut session, Action::Undo).await, Err("Nothing to undo."));
    }

    #[tokio::test]
    async fn an_avatar_chosen_elsewhere_ends_the_undo() {
        let (server, mut session) = (Server::start().await, Session::default());
        server.wear(&mut session, B).await.unwrap();
        server.wears(C);
        assert_eq!(server.say(&mut session, Action::Undo).await, Err("Nothing to undo."));
        server.wears(B);
        assert_eq!(server.say(&mut session, Action::Undo).await, Err("Nothing to undo."));
        assert_eq!(server.commands(), 1);
    }

    #[tokio::test]
    async fn a_failed_or_dropped_undo_can_be_asked_for_again() {
        let (server, mut session) = (Server::start().await, Session::default());
        server.wear(&mut session, B).await.unwrap();
        server.does(Does::Answers(502));
        assert!(server.say(&mut session, Action::Undo).await.is_err());
        server.interrupt(&mut session, Action::Undo).await;
        server.say(&mut session, Action::Undo).await.unwrap();
        assert_eq!(server.worn(), A);
    }

    #[tokio::test]
    async fn a_dropped_undo_that_worked_is_not_sent_again() {
        let (server, mut session) = (Server::start().await, Session::default());
        server.wear(&mut session, B).await.unwrap();
        server.interrupt(&mut session, Action::Undo).await;
        server.wears(A);
        let sent = server.commands();
        assert!(server.say(&mut session, Action::Undo).await.is_err());
        assert_eq!(server.commands(), sent);
    }

    #[tokio::test]
    async fn a_refused_wear_leaves_the_change_before_it_to_undo() {
        for status in [403, 502] {
            let (server, mut session) = (Server::start().await, Session::default());
            server.wear(&mut session, B).await.unwrap();
            server.does(Does::Answers(status));
            assert!(server.wear(&mut session, C).await.is_err());
            server.does(Does::Wears);
            server.say(&mut session, Action::Undo).await.unwrap();
            assert_eq!(server.worn(), A);
        }
    }

    #[tokio::test]
    async fn a_wear_that_worked_but_was_answered_with_an_error_is_the_one_undone() {
        let (server, mut session) = (Server::start().await, Session::default());
        server.wear(&mut session, B).await.unwrap();
        server.does(Does::WearsAndAnswers(502));
        assert!(server.wear(&mut session, C).await.is_err());
        server.does(Does::Wears);
        server.say(&mut session, Action::Undo).await.unwrap();
        assert_eq!(server.worn(), B);
    }

    #[test]
    fn only_the_servers_own_answer_settles_a_command() {
        assert!(answered("/1/voice/pc/command answered 409") && answered("/1/voice/pc/command answered 502"));
        for error in ["/x answered 504", "/x answered 408", "/x timed out", "connection reset"] {
            assert!(!answered(error), "{error}");
        }
    }

    #[test]
    fn parameters_in_folders_can_be_in_a_preset() {
        let valid = |name: &str| valid_values(&BTreeMap::from([(name.to_owned(), json!(true))]));
        assert!(valid("Jacket") && valid("Clothes/Upper/Jacket"));
        assert!(valid(&format!("Clothes/{}", "x".repeat(248))));
        assert!(!valid(&format!("Clothes/{}", "x".repeat(249))));
        for name in ["", "/Jacket", "Clothes/", "Clothes//Jacket", "Clothes/ /Jacket", "Clothes/*", "Cl{a,b}", "a\n"] {
            assert!(!valid(name), "{name:?}");
        }
    }

    #[test]
    fn model_results_cannot_supply_arguments_or_fall_back_to_the_first_option() {
        let list = vec![("wear Ember".into(), Action::Wear("one".into()))];
        for response in
            [r#"{"id":null}"#, r#"{"id":1}"#, r#"{"id":-1}"#, r#"{"id":"0"}"#, r#"{"id":0,"url":"other"}"#, "{}"]
        {
            assert!(choose(response.as_bytes(), &list).is_err());
        }
        assert_eq!(choose(br#"{"id":0}"#, &list).unwrap(), Action::Wear("one".into()));
    }

    #[test]
    fn duplicate_names_and_unconfigured_parameter_writes_are_rejected() {
        let mut o: Options = serde_json::from_str(include_str!("example.json")).unwrap();
        let p = o.accounts.values_mut().next().unwrap();
        p.phrases.insert("  WEAR  ember".into(), "wear Ember".into());
        assert!(p.validate().is_err());
        let mut edited = p.presets.clone();
        edited.get_mut("night mode").unwrap().values.insert("Other".into(), json!(true));
        assert!(resolve(p, "night mode", edited).is_err());
    }

    fn example() -> (Profile, &'static str, &'static str) {
        let mut o: Options = serde_json::from_str(include_str!("example.json")).unwrap();
        let account = o.accounts.keys().next().unwrap().clone();
        (o.accounts.remove(&account).unwrap(), "wear Ember", "avtr_00000000-0000-0000-0000-000000000001")
    }
    fn refused(p: &mut Profile, phrases: &[&str]) {
        let (_, target, destination) = example();
        for heard in phrases {
            assert!(p.learn(heard, target, destination).is_err(), "{heard:?}");
        }
        assert!(p.validate().is_ok());
    }

    #[test]
    fn a_correction_cannot_be_a_command_said_with_fillers_punctuation_or_other_spacing() {
        let (mut p, ..) = example();
        let count = p.phrases.len();
        refused(
            &mut p,
            &[
                "Okay, cancel.",
                "please undo that",
                "um, confirm save, thanks",
                "Cancel!",
                "can cel",
                "CANCEL",
                "undo-that",
                "hey wear ember",
                "wear em'ber",
                "wearember",
                "vær så snill who joined",
                "Who joined, takk",
                "er du snill, turn off do not disturb",
                "switch to ember please",
                "load night-mode",
            ],
        );
        assert_eq!(p.phrases.len(), count);
    }

    #[test]
    fn a_correction_cannot_hold_cancel_confirm_undo_or_save_in_other_words() {
        let (mut p, ..) = example();
        p.phrases.insert("avbryt".into(), "cancel".into());
        p.phrases.insert("angre det".into(), "undo that".into());
        p.phrases.insert("bekreft".into(), "confirm save".into());
        refused(
            &mut p,
            &[
                "no cancel that",
                "wear ember cancel",
                "please undo that now",
                "yes confirm save it",
                "save as night mode now",
                "Avbryt!",
                "ok avbryt",
                "nei avbryt",
                "angre det nå",
                "ja, bekreft",
            ],
        );
        // A word that only holds one is another word.
        let (_, target, destination) = example();
        p.learn("wear cancellation", target, destination).unwrap();
    }

    #[test]
    fn a_correction_cannot_be_a_unicode_variant_of_a_command() {
        let (mut p, ..) = example();
        p.avatars.insert("Straße".into(), A.into());
        p.avatars.insert("Blåbær".into(), B.into());
        refused(
            &mut p,
            &[
                "ｃａｎｃｅｌ",
                "Ｗｅａｒ　Ｅｍｂｅｒ",
                "wear\u{a0}Ember",
                "wear ember…",
                "«wear ember»",
                "wear strasse",
                "WEAR STRASSE",
                "Wear BLÅBÆR.",
                // What the agent cannot fold as the worker does is refused, not guessed at.
                "wear bla\u{30a}bær",
                "wear ﬁre",
                "wear ember™",
                "wear ẞ",
                "cancel\u{200b}",
                "😅",
            ],
        );
        // Letters keep their marks, as in the worker: å and a are different letters.
        let (_, target, destination) = example();
        p.learn("wear blabar", target, destination).unwrap();
    }

    #[test]
    fn a_correction_cannot_be_what_silence_is_heard_as() {
        let (mut p, ..) = example();
        refused(
            &mut p,
            &[
                "Thank you.",
                "Okay. Thank you.",
                "Thanks for watching!",
                "you",
                "Bye-bye.",
                "Takk for at du så på.",
                "Teksting av Nicolai Winther",
                "okay",
                "Takk.",
                "um, uh",
                "...",
                "ok no",
            ],
        );
    }

    #[test]
    fn a_misheard_phrase_in_english_or_norwegian_is_learned_once() {
        let (mut p, target, destination) = example();
        for heard in ["Wear Amber.", "where ember", "ta på meg Ember", "Bruk glød, takk!"] {
            p.learn(heard, target, destination).unwrap();
            assert_eq!(p.phrases[heard], target);
        }
        assert!(p.validate().is_ok());
        refused(&mut p, &["wear amber", "please where ember", "TA PÅ MEG EMBER", "bruk glød"]);
        assert!(p.teachable().contains(&(target.to_owned(), destination.to_owned())));
        assert!(p.learn("put this on", target, "avtr_00000000-0000-0000-0000-00000000000f").is_err());
        assert!(p.learn("put this on", "cancel", "cancel").is_err());
    }

    #[test]
    fn undo_is_bound_to_the_game_and_subject_to_safe_avatar_selection() {
        let id = "avtr_00000000-0000-0000-0000-000000000001";
        let ctx = Context {
            session: "new".into(),
            account_id: "account".into(),
            restricted: true,
            avatar_id: None,
            safe_avatar_id: Some(id.into()),
        };
        assert!(ctx.allows(id));
        assert!(!ctx.allows("avtr_00000000-0000-0000-0000-000000000002"));
        let mut s = Session {
            key: "old".into(),
            undo: Some(Undo::Avatar { from: id.into(), worn: B.into() }),
            ..Default::default()
        };
        s.bind(&ctx);
        assert!(s.undo.is_none());
    }
}
