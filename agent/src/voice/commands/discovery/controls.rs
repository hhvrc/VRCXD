//! Natural wording for the menu controls of the avatar worn now. The sentences and the guards of the
//! retry come from V2OSC (`web/commands.js`, `web/retry.js`). A sentence must be a request from start
//! to end: a control named inside one is never a command. What is only similar is asked about first.
use super::*;

/// Longer sentences are talk.
const MAX_WORDS: usize = 12;
/// What V2OSC takes for the same name heard wrong, for the whole name and for each of its words.
const SIMILAR: f64 = 0.86;
const SIMILAR_WORD: f64 = 0.7;
/// How much closer than the next control it has to be.
const LEAD: f64 = 0.04;

#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) enum Wish {
    Flip,
    On,
    Off,
    Percent(u16),
    Number(u16),
}

#[derive(Clone, Debug, PartialEq)]
struct Reading {
    name: String,
    wish: Wish,
    /// A verb says that something is asked for. “Hat off” has none.
    explicit: bool,
    /// Heard in a way that can also be the start of another sentence.
    doubtful: bool,
}

#[derive(Clone, Debug, PartialEq)]
pub(super) struct Found {
    pub(super) key: String,
    pub(super) label: String,
    pub(super) menu: String,
    /// The name as it was said, which is what a confirmation is remembered under.
    pub(super) name: String,
    pub(super) wish: Wish,
    pub(super) explicit: bool,
}

#[derive(Clone, Debug, PartialEq)]
pub(super) enum Outcome {
    Nothing,
    /// It can run. With true a remembered confirmation decided it.
    Change(Found, bool),
    /// It needs a yes. With true that yes teaches a name.
    Confirm(Found, bool),
    Choose(Vec<Found>),
    /// It is about a control, but nothing may change. With true the request had a verb.
    Explain(String, bool),
}

/// Whole-sentence requests as what comes before and after the name.
const FORMS: &[(&str, &str, Wish)] = &[
    ("turn on ", "", Wish::On),
    ("toggle on ", "", Wish::On),
    ("switch on ", "", Wish::On),
    ("put on ", "", Wish::On),
    ("enable ", "", Wish::On),
    ("activate ", "", Wish::On),
    ("show ", "", Wish::On),
    ("toggle ", " on", Wish::On),
    ("put ", " on", Wish::On),
    ("put ", " back on", Wish::On),
    ("turn off ", "", Wish::Off),
    ("toggle off ", "", Wish::Off),
    ("switch off ", "", Wish::Off),
    ("take off ", "", Wish::Off),
    ("disable ", "", Wish::Off),
    ("deactivate ", "", Wish::Off),
    ("remove ", "", Wish::Off),
    ("hide ", "", Wish::Off),
    ("toggle ", " off", Wish::Off),
    ("take ", " off", Wish::Off),
    ("toggle ", "", Wish::Flip),
    ("flip ", "", Wish::Flip),
];
/// How “toggle” is misheard. It is asked about.
const MISHEARD: &[&str] = &["toggled ", "tuggled "];
const VERBS: &[&str] = &["set ", "change ", "turn ", "switch ", "make ", "use ", "pick ", "select ", "choose "];

const UNITS: [&str; 20] = [
    "zero",
    "one",
    "two",
    "three",
    "four",
    "five",
    "six",
    "seven",
    "eight",
    "nine",
    "ten",
    "eleven",
    "twelve",
    "thirteen",
    "fourteen",
    "fifteen",
    "sixteen",
    "seventeen",
    "eighteen",
    "nineteen",
];
const TENS: [&str; 8] = ["twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

fn below_hundred(words: &[String]) -> Option<(u16, usize)> {
    let first = words.first()?;
    if let Some(n) = UNITS.iter().position(|w| w == first) {
        return Some((n as u16, 1));
    }
    let tens = (TENS.iter().position(|w| w == first)? as u16 + 2) * 10;
    match words.get(1).and_then(|w| UNITS[1..10].iter().position(|unit| unit == w)) {
        Some(n) => Some((tens + n as u16 + 1, 2)),
        None => Some((tens, 1)),
    }
}

/// The number the words start with, and how many of them it takes.
fn number_at(words: &[String]) -> Option<(u16, usize)> {
    let word = |i: usize| words.get(i).map(String::as_str);
    let (hundreds, used) = match (word(0)?, word(1)) {
        ("hundred", _) => (1, 1),
        ("a", Some("hundred")) => (1, 2),
        (first, Some("hundred")) => match UNITS[1..10].iter().position(|unit| *unit == first) {
            Some(n) => (n as u16 + 1, 2),
            None => return below_hundred(words),
        },
        _ => return below_hundred(words),
    };
    let more = used + usize::from(word(used) == Some("and"));
    match below_hundred(&words[more..]).filter(|(n, _)| *n > 0) {
        Some((n, count)) => Some((hundreds * 100 + n, more + count)),
        None => Some((hundreds * 100, used)),
    }
}

/// The words with every number in digits, so that “jacket two” is “Jacket 2”.
pub(super) fn folded(text: &str) -> String {
    let words = spoken(text).0;
    let (mut out, mut at) = (Vec::new(), 0);
    while at < words.len() {
        let (word, used) = match number_at(&words[at..]) {
            Some((n, used)) => (n.to_string(), used),
            None => (words[at].clone(), 1),
        };
        out.push(word);
        at += used;
    }
    out.join(" ")
}

/// “1.5” and “-5” lose their point and sign in a transcript's words. They must never become 15 or 5.
fn unsafe_number(original: &str) -> bool {
    let chars: Vec<_> = original.chars().collect();
    chars.windows(2).enumerate().any(|(i, pair)| {
        pair[1].is_ascii_digit()
            && match pair[0] {
                '.' | ',' => true,
                '-' | '−' | '–' => i == 0 || chars[i - 1].is_whitespace(),
                _ => false,
            }
    })
}

fn digits(word: &str) -> Option<u16> {
    word.bytes().all(|b| b.is_ascii_digit()).then(|| word.parse().ok()).flatten()
}

fn value(tail: &[&str]) -> Option<Wish> {
    let tail = match tail {
        ["to" | "at", rest @ ..] | ["up" | "down", "to", rest @ ..] => rest,
        _ => tail,
    };
    let tail = match tail {
        ["option" | "number", rest @ ..] => rest,
        _ => tail,
    };
    match tail {
        ["on"] => Some(Wish::On),
        ["off"] => Some(Wish::Off),
        ["max" | "maximum" | "full"] => Some(Wish::Percent(100)),
        ["half" | "halfway"] => Some(Wish::Percent(50)),
        ["min" | "minimum"] => Some(Wish::Percent(0)),
        [n] => digits(n).map(Wish::Number),
        [n, "percent"] => digits(n).map(Wish::Percent),
        _ => None,
    }
}

fn own(name: &str) -> &str {
    name.strip_prefix("my ").or_else(|| name.strip_prefix("the ")).unwrap_or(name)
}

fn readings(original: &str) -> Vec<Reading> {
    if unsafe_number(original) {
        return Vec::new();
    }
    let text = folded(&plain(&original.replace('%', " percent ")));
    let text = quick::without_request(&text);
    let text = text.strip_prefix("please ").unwrap_or(text);
    let text = text.strip_suffix(" for me").unwrap_or(text);
    if text.is_empty()
        || text.split(' ').count() > MAX_WORDS
        || agreed(text)
        || dismissed(text, true)
        || check_in(text)
        || NOISE.contains(&text)
        || direct_question(text)
        || guard::asks_about_an_action(text)
    {
        return Vec::new();
    }
    let mut found = Vec::new();
    let mut add = |name: &str, wish, explicit, doubtful| {
        if valid_name(name) {
            found.push(Reading { name: name.to_owned(), wish, explicit, doubtful });
        }
    };
    for (start, end, wish) in FORMS {
        if let Some(name) = text.strip_prefix(start).and_then(|s| s.strip_suffix(end)) {
            add(name, *wish, true, false);
        }
    }
    for start in MISHEARD {
        if let Some(name) = text.strip_prefix(start) {
            add(name, Wish::Flip, true, true);
        }
    }
    // Whisper ends a question with a mark. “Hat off?” is not certain to be a request.
    let asked = original.trim_end().ends_with('?');
    let verb = VERBS.iter().find_map(|verb| text.strip_prefix(verb));
    for (rest, explicit) in [(verb, true), (Some(text), false)] {
        let Some(rest) = rest else { continue };
        let words: Vec<_> = rest.split(' ').collect();
        for at in 1..words.len() {
            let name = words[..at].join(" ");
            if let Some(wish) = value(&words[at..]) {
                add(&name, wish, explicit, asked && !explicit);
            }
            // “Two” and “to” sound the same, and so do “four” and “for”. It can also be a cut off sentence.
            match words[at..] {
                ["to" | "too"] => add(&name, Wish::Number(2), explicit, true),
                ["for"] => add(&name, Wish::Number(4), explicit, true),
                _ => {}
            }
        }
    }
    add(text, Wish::Flip, false, asked);
    found
}

/// The raw value to send, or why the control has none for this.
pub(super) fn raw(control: &osc::ControlInfo, wish: Wish) -> std::result::Result<Value, String> {
    let label = &control.label;
    let switch = |on: bool| on != control.inverted;
    match (control.kind.as_str(), wish) {
        ("bool", Wish::On) => Ok(json!(switch(true))),
        ("bool", Wish::Off) => Ok(json!(switch(false))),
        ("bool", Wish::Flip) => control
            .value
            .as_bool()
            .map(|now| json!(!now))
            .ok_or_else(|| format!("VRChat doesn't show the state of {label} yet. Say on or off.")),
        ("bool", _) => Err(format!("{label} only turns on and off. Nothing changed.")),
        ("int", Wish::On | Wish::Off | Wish::Flip) => {
            let now = control
                .value
                .as_u64()
                .ok_or_else(|| format!("VRChat doesn't show the state of {label} yet. Say a number."))?;
            let set = match wish {
                Wish::Flip => now == 0,
                _ => switch(wish == Wish::On),
            };
            // A style that is on already stays the style it is.
            Ok(json!(if set { now.max(1) } else { 0 }))
        }
        ("int", Wish::Number(n)) if n <= 255 => Ok(json!(n)),
        ("int", _) => Err(format!("{label} takes a whole number from 0 to 255. Nothing changed.")),
        ("float", Wish::Off) => raw(control, Wish::Percent(0)),
        ("float", Wish::Number(n) | Wish::Percent(n)) if n <= 100 => {
            Ok(json!(f64::from(if control.inverted { 100 - n } else { n }) / 100.0))
        }
        ("float", _) => Err(format!("{label} is a slider. Say 0 to 100 percent. Nothing changed.")),
        _ => Err(format!("I can't change {label}.")),
    }
}

/// What a wish does, for a question.
fn describe(found: &Found) -> String {
    let label = &found.label;
    match found.wish {
        Wish::Flip => format!("switch {label}"),
        Wish::On => format!("turn {label} on"),
        Wish::Off => format!("turn {label} off"),
        Wish::Percent(n) => format!("set {label} to {n} percent"),
        Wish::Number(n) => format!("set {label} to {n}"),
    }
}

/// The name of the menu a control is in, without the menus around it.
fn submenu(menu: &str) -> &str {
    menu.rsplit(['›', '/', '>']).next().unwrap_or(menu).trim()
}

fn compact(name: &str) -> String {
    folded(name).replace(' ', "")
}

fn names(control: &osc::ControlInfo) -> impl Iterator<Item = &String> {
    std::iter::once(&control.label).chain(&control.aliases)
}

fn named(control: &osc::ControlInfo, said: &str, with_menu: bool) -> bool {
    let said = [said.replace(' ', ""), own(said).replace(' ', "")];
    let is = |name: String| !name.is_empty() && said.contains(&name);
    if with_menu {
        let menu = submenu(&control.menu);
        return !menu.is_empty() && names(control).any(|name| is(compact(&format!("{menu} {name}"))));
    }
    names(control).any(|name| is(compact(name)))
}

/// Python's `SequenceMatcher.ratio` for short strings, as V2OSC's `likeness`.
fn likeness(a: &str, b: &str) -> f64 {
    fn shared(a: &[char], b: &[char]) -> usize {
        let (mut best, mut at, mut from) = (0, 0, 0);
        for i in 0..a.len() {
            for j in 0..b.len() {
                let n = a[i..].iter().zip(&b[j..]).take_while(|(x, y)| x == y).count();
                if n > best {
                    (best, at, from) = (n, i, j);
                }
            }
        }
        if best == 0 { 0 } else { best + shared(&a[..at], &b[..from]) + shared(&a[at + best..], &b[from + best..]) }
    }
    let (a, b): (Vec<_>, Vec<_>) = (a.chars().take(64).collect(), b.chars().take(64).collect());
    if a.is_empty() || b.is_empty() {
        return 0.0;
    }
    (2 * shared(&a, &b)) as f64 / (a.len() + b.len()) as f64
}

/// How alike two names are, or nothing when a word that decides the meaning differs.
fn similar(said: &str, name: &str) -> Option<f64> {
    let (heard, wanted): (Vec<_>, Vec<_>) = (said.split(' ').collect(), name.split(' ').collect());
    // Short names are one letter away from too many other words.
    if heard.len() != wanted.len() || said.chars().count() < 4 || name.chars().count() < 4 {
        return None;
    }
    let decides =
        |w: &str| digits(w).is_some() || matches!(w, "on" | "off" | "max" | "half" | "full" | "left" | "right");
    for (a, b) in heard.iter().zip(&wanted) {
        if a != b
            && (decides(a) || decides(b) || a.starts_with("un") != b.starts_with("un") || likeness(a, b) < SIMILAR_WORD)
        {
            return None;
        }
    }
    let score = likeness(&heard.concat(), &wanted.concat());
    // Speech recognition can substitute a vowel in a short word. Offer a confirmation only.
    let vowel = |c: char| "aeiou".contains(c);
    let vowel_change = said.len() >= 6
        && said.is_ascii()
        && said.len() == name.len()
        && name.is_ascii()
        && said.chars().zip(name.chars()).all(|(a, b)| a == b || vowel(a) && vowel(b));
    (score >= SIMILAR || (vowel_change && score >= 5.0 / 6.0)).then_some(score)
}

fn found(control: &osc::ControlInfo, reading: &Reading) -> Found {
    Found {
        key: control.key.clone(),
        label: control.label.clone(),
        menu: control.menu.clone(),
        name: own(&reading.name).to_owned(),
        wish: reading.wish,
        explicit: reading.explicit,
    }
}

/// Whether the words can be about a control of this kind. “Hat” alone can only be a switch: the name
/// of a slider or a style says nothing to do. Only a style takes the “two” that was heard as “to”.
fn says(control: &osc::ControlInfo, reading: &Reading) -> bool {
    match reading.wish {
        Wish::Flip => reading.explicit || control.kind == "bool",
        Wish::Number(_) => !reading.doubtful || control.kind == "int",
        _ => true,
    }
}

/// What a sentence asks of these controls. `saved` is the parameter confirmed earlier for a name on
/// this avatar, and how certain that is.
pub(super) fn interpret(
    original: &str,
    controls: &[osc::ControlInfo],
    saved: impl Fn(&str) -> Option<(String, u8)>,
) -> Outcome {
    let refused = guard::refusal(original).is_some();
    // With a refusal only a name that holds the word itself is left, and “No, shirt on” is no name.
    let body = original.trim_end_matches(|c: char| c.is_whitespace() || ".!?".contains(c));
    if refused && body.contains(['.', ',', ';', ':', '!', '?', '…', '\n']) {
        return Outcome::Nothing;
    }
    let readings = readings(original);
    for with_menu in [false, true] {
        let mut hits: Vec<(Found, bool)> = Vec::new();
        let mut why = None;
        for reading in &readings {
            for control in controls.iter().filter(|c| named(c, &reading.name, with_menu) && says(c, reading)) {
                match raw(control, reading.wish) {
                    Ok(_) => {
                        let hit = found(control, reading);
                        match hits.iter_mut().find(|(h, _)| h.key == hit.key && h.wish == hit.wish) {
                            Some((known, doubtful)) => {
                                known.explicit |= hit.explicit;
                                *doubtful &= reading.doubtful;
                            }
                            None => hits.push((hit, reading.doubtful)),
                        }
                    }
                    // A doubtful ending is no reason to explain anything.
                    Err(reason) if !reading.doubtful => why = why.or(Some((reason, reading.explicit))),
                    Err(_) => {}
                }
            }
        }
        if hits.iter().any(|(_, doubtful)| !doubtful) {
            hits.retain(|(_, doubtful)| !doubtful);
        }
        match hits.as_slice() {
            [] => {
                if let Some((reason, explicit)) = why {
                    return Outcome::Explain(reason, explicit);
                }
            }
            [(hit, true)] => return Outcome::Confirm(hit.clone(), false),
            // The name meant another control before.
            [(hit, _)] if saved(&hit.name).is_some_and(|(key, _)| key != hit.key) => {
                return Outcome::Confirm(hit.clone(), true);
            }
            [(hit, _)] => return Outcome::Change(hit.clone(), false),
            [(first, _), ..] => {
                if !hits.iter().all(|(h, _)| h.wish == first.wish && h.name == first.name) {
                    let explicit = hits.iter().any(|(h, _)| h.explicit);
                    return Outcome::Explain(
                        "That could mean more than one control. Nothing changed.".into(),
                        explicit,
                    );
                }
                if let Some((key, 2)) = saved(&first.name)
                    && let Some((hit, false)) = hits.iter().find(|(h, _)| h.key == key)
                {
                    return Outcome::Change(hit.clone(), true);
                }
                return Outcome::Choose(hits.into_iter().map(|(hit, _)| hit).collect());
            }
        }
    }
    // “Put on Ember” can be about an avatar, whose name is looked up next.
    if refused || query(&plain(original)).is_some() {
        return Outcome::Nothing;
    }
    for reading in &readings {
        let Some((key, confirmations)) = saved(own(&reading.name)) else { continue };
        let Some(control) = controls.iter().find(|c| c.key == key && says(c, reading) && raw(c, reading.wish).is_ok())
        else {
            continue;
        };
        let hit = found(control, reading);
        return if confirmations >= 2 && !reading.doubtful {
            Outcome::Change(hit, true)
        } else {
            Outcome::Confirm(hit, true)
        };
    }
    let mut close: Vec<(f64, Found)> = Vec::new();
    for reading in &readings {
        for control in controls.iter().filter(|c| says(c, reading) && raw(c, reading.wish).is_ok()) {
            let best = names(control).filter_map(|name| similar(own(&reading.name), &folded(name))).fold(0.0, f64::max);
            if best > 0.0 {
                close.push((best, found(control, reading)));
            }
        }
    }
    close.sort_by(|a, b| b.0.total_cmp(&a.0));
    let Some((score, best)) = close.first() else { return Outcome::Nothing };
    // Two controls that are as close, or one that could mean two things, leave nothing to offer.
    if close.iter().any(|(s, f)| score - s < LEAD && (f.key != best.key || f.wish != best.wish)) {
        return Outcome::Nothing;
    }
    Outcome::Confirm(best.clone(), true)
}

/// The option a reply picks: a yes to a single one, else its menu, its full name or its place.
pub(super) fn pick<'a>(options: &'a [Found], words: &str) -> Option<&'a Found> {
    if let [only] = options {
        return agreed(words).then_some(only);
    }
    if let Some(at) = number(words) {
        return options.get(at);
    }
    let said = words.strip_prefix("the ").unwrap_or(words);
    let said = compact(said.strip_suffix(" one").unwrap_or(said));
    let mut hits = options.iter().filter(|o| {
        let menu = submenu(&o.menu);
        !menu.is_empty() && (compact(menu) == said || compact(&format!("{menu} {}", o.label)) == said)
    });
    let first = hits.next()?;
    hits.next().is_none().then_some(first)
}

/// What takes the last change back, whichever kind it was. V2OSC's “switch back” is only for avatars.
pub(super) fn undo_request(words: &str) -> bool {
    let words = quick::without_request(words);
    matches!(
        words.strip_prefix("please ").unwrap_or(words),
        "undo"
            | "undo it"
            | "undo that"
            | "undo the last change"
            | "undo my last change"
            | "revert that"
            | "revert it"
            | "switch back"
            | "switch it back"
            | "change back"
            | "change it back"
            | "put it back"
            | "turn it back"
    )
}

/// “Turn it back on” names no control. It means the one that was just changed, and asks for a state
/// instead of whatever taking the last change back would bring.
pub(super) fn pronoun(words: &str) -> Option<Wish> {
    let words = quick::without_request(words);
    match words.strip_prefix("please ").unwrap_or(words) {
        "turn it on" | "turn it back on" | "put it on" | "put it back on" | "switch it on" | "switch it back on" => {
            Some(Wish::On)
        }
        "turn it off" | "turn it back off" | "turn it off again" | "take it off" | "take it back off"
        | "take it off again" | "switch it off" | "switch it back off" => Some(Wish::Off),
        "turn it on again" | "put it on again" => Some(Wish::On),
        _ => None,
    }
}

/// Asks for the avatar worn before this one, as V2OSC's “switch back”.
pub(super) fn previous_avatar(words: &str) -> bool {
    let words = quick::without_request(words);
    let words = words.strip_prefix("please ").unwrap_or(words);
    let start = ["go back to ", "switch back to ", "change back to ", "switch to ", "change to ", "wear ", "put on "];
    start.iter().find_map(|s| words.strip_prefix(s)).is_some_and(|avatar| {
        matches!(own(avatar), "previous avatar" | "last avatar" | "old avatar" | "avatar from before")
    })
}

/// How long “it” still means the control that was changed last.
const REFERS: Duration = Duration::from_secs(120);

impl Dialogue {
    /// Keeps the avatar worn before this one, also when it was changed in the game.
    pub(super) fn notice_avatar(&mut self, ctx: &Context) {
        if ctx.avatar_id.is_some() && ctx.avatar_id != self.worn {
            self.previous = std::mem::replace(&mut self.worn, ctx.avatar_id.clone());
        }
    }

    /// The control “it” is on this avatar.
    pub(super) fn it(&self, ctx: &Context) -> Option<&Found> {
        let (at, avatar, hit) = self.last_control.as_ref()?;
        (at.elapsed() < REFERS && ctx.avatar_id.as_ref() == Some(avatar)).then_some(hit)
    }

    async fn menu(&self, avatar: &str) -> Result<Vec<osc::ControlInfo>> {
        // A test must never reach a game that runs on the same PC.
        #[cfg(test)]
        if cfg!(test) {
            return self.fake_controls.clone().ok_or("No avatar controls in this test.");
        }
        self.controls(avatar).await
    }

    async fn heard_control(&self, o: &Options, ctx: &Context, original: &str) -> Outcome {
        let Some(avatar) = ctx.avatar_id.as_deref().filter(|_| o.quick_controls && !ctx.restricted) else {
            return Outcome::Nothing;
        };
        let words = plain(original);
        // Any other request for an avatar or a friend is left alone, and most talk needs no lookup.
        if query(&words).is_some() && !quick::without_request(&words).starts_with("put on ")
            || readings(original).is_empty()
        {
            return Outcome::Nothing;
        }
        // Without OSC the older wordings still say why nothing works.
        let Ok(controls) = self.menu(avatar).await else { return Outcome::Nothing };
        interpret(original, &controls, |name| {
            let saved = self.remembered(name, Some(avatar))?;
            Some((saved.parameter.clone()?, saved.confirmations))
        })
    }

    /// Whether what the worker answered as talk was certain to be a command for this PC.
    pub(super) async fn takes_back(&self, o: &Options, ctx: Option<&Context>, heard: &str) -> bool {
        let words = plain(heard);
        let Some(ctx) = ctx.filter(|_| !NOISE.contains(&words.as_str())) else { return false };
        if undo_request(&words)
            || o.discover_names && self.previous.is_some() && previous_avatar(&words)
            || o.quick_controls && !ctx.restricted && pronoun(&words).is_some() && self.it(ctx).is_some()
            || o.quick_controls
                && quick::parse(&words, heard).is_some_and(|a| !matches!(a, Action::Toggle(..) | Action::Level(..)))
        {
            return true;
        }
        match self.heard_control(o, ctx, heard).await {
            Outcome::Nothing => false,
            Outcome::Change(..) => true,
            // A question of the agent's own only replaces an answer to something asked for in so many words.
            Outcome::Confirm(hit, _) => hit.explicit,
            Outcome::Choose(hits) => hits.iter().any(|h| h.explicit),
            Outcome::Explain(_, explicit) => explicit,
        }
    }

    /// None when the sentence is not about a control of this avatar.
    pub(super) async fn control(&mut self, o: &Options, ctx: &Context, original: &str) -> Result<Option<Reply>> {
        let (options, learn) = match self.heard_control(o, ctx, original).await {
            Outcome::Nothing => return Ok(None),
            Outcome::Explain(reason, _) => return Ok(Some(Reply::Message(reason))),
            Outcome::Change(hit, reused) => {
                if reused {
                    self.last_match = self.remembered(&hit.name, ctx.avatar_id.as_deref()).cloned();
                }
                return self.change(ctx, &hit).await.map(Some);
            }
            Outcome::Confirm(hit, learn) => (vec![hit], learn),
            Outcome::Choose(hits) => (hits, true),
        };
        let avatar = ctx.avatar_id.clone().ok_or("No avatar loaded.")?;
        let name = options[0].name.clone();
        let shortest = options.iter().min_by_key(|h| h.key.len()).unwrap_or(&options[0]).clone();
        let copies = options.len() > 1
            && options.iter().all(|h| h.key == shortest.key || h.key.ends_with(&format!("_{}", shortest.key)));
        let menus: Vec<_> = options.iter().map(|h| plain(submenu(&h.menu))).collect();
        let distinct = menus.iter().all(|m| !m.is_empty()) && menus.iter().collect::<HashSet<_>>().len() == menus.len();
        let (options, msg) = if let [only] = options.as_slice() {
            let msg = format!("Did you want to {}?", describe(only));
            (options, msg)
        } else if copies {
            // A prefixed copy may have the same label as the original. Never change both.
            (vec![shortest], format!("There are duplicate {name} controls. Try the shorter one?"))
        } else if options.len() <= 3 && distinct {
            (options, format!("Which {name}, {}?", menus.join(" or ")))
        } else {
            return Ok(Some(Reply::Message(format!("This avatar has several {name} controls. I left them alone."))));
        };
        self.ask(o, Question::Control { avatar, options, learn }, msg).await.map(Some)
    }

    /// The controls are read again, as the game's own menu can have changed them since the question.
    pub(super) async fn change(&mut self, ctx: &Context, hit: &Found) -> Result<Reply> {
        let avatar = ctx.avatar_id.as_deref().filter(|_| !ctx.restricted).ok_or(UNAVAILABLE)?;
        let controls = self.menu(avatar).await?;
        let control = controls.iter().find(|c| c.key == hit.key).ok_or("That control changed. Try again.")?;
        Ok(match raw(control, hit.wish) {
            Ok(value) => {
                self.last_control = Some((Instant::now(), avatar.to_owned(), hit.clone()));
                Reply::Run(Action::Parameters(avatar.into(), Values::from([(control.key.clone(), value)])))
            }
            Err(reason) => Reply::Message(reason),
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn control(key: &str, label: &str, menu: &str, value: Value) -> osc::ControlInfo {
        let kind = if value.is_boolean() {
            "bool"
        } else if value.is_f64() {
            "float"
        } else {
            "int"
        };
        osc::ControlInfo {
            key: key.into(),
            label: label.into(),
            menu: menu.into(),
            kind: kind.into(),
            aliases: vec![],
            value,
            inverted: false,
        }
    }
    fn menu() -> Vec<osc::ControlInfo> {
        let mut list = vec![
            control("VF1_Hat", "Hat", "Clothes", json!(true)),
            control("Jacket", "Jacket", "Clothes", json!(false)),
            control("Glow", "Glow", "Lights", json!(0.25)),
            control("Style", "Hair Style", "Hair", json!(5)),
            control("Shirt2", "Shirt 2", "Clothes", json!(false)),
            control("NoPants", "No Pants", "Clothes", json!(false)),
            control("HideTail", "Tail", "Body", json!(true)),
        ];
        list[0].aliases = vec!["robo cap".into()];
        list[6].inverted = true;
        list
    }
    fn hear(said: &str) -> Outcome {
        interpret(said, &menu(), |_| None)
    }
    /// The parameter and raw value of what runs at once.
    fn runs(said: &str) -> Option<(String, Value)> {
        let list = menu();
        let Outcome::Change(hit, _) = interpret(said, &list, |_| None) else { return None };
        let control = list.iter().find(|c| c.key == hit.key).unwrap();
        Some((hit.key, raw(control, hit.wish).unwrap()))
    }

    #[test]
    fn natural_wording_sets_the_named_control() {
        for (said, key, value) in [
            ("Hat.", "VF1_Hat", json!(false)),
            ("hat on", "VF1_Hat", json!(true)),
            ("Hat off!", "VF1_Hat", json!(false)),
            ("Hey Claude, take off my hat, please.", "VF1_Hat", json!(false)),
            ("take the hat off", "VF1_Hat", json!(false)),
            ("Robocap off", "VF1_Hat", json!(false)),
            ("put on my jacket", "Jacket", json!(true)),
            ("Put my jacket back on", "Jacket", json!(true)),
            ("Can you turn my jacket on?", "Jacket", json!(true)),
            ("toggle jacket", "Jacket", json!(true)),
            ("shirt two on", "Shirt2", json!(true)),
            ("set glow to fifty percent", "Glow", json!(0.5)),
            ("Glow 45%", "Glow", json!(0.45)),
            ("turn the glow up to half", "Glow", json!(0.5)),
            ("glow to max", "Glow", json!(1.0)),
            ("glow off", "Glow", json!(0.0)),
            ("set glow to forty two", "Glow", json!(0.42)),
            ("glow one hundred", "Glow", json!(1.0)),
            ("hair style 12", "Style", json!(12)),
            ("set hair style to number three", "Style", json!(3)),
            ("change hair style to two hundred fifty five", "Style", json!(255)),
            ("hair style off", "Style", json!(0)),
            // It is on already, and stays the style it is.
            ("hair style on", "Style", json!(5)),
            ("clothes hat off", "VF1_Hat", json!(false)),
            // The parameter hides the tail, so its raw value is the other way around.
            ("tail on", "HideTail", json!(false)),
            ("take off the tail", "HideTail", json!(true)),
            ("no pants on", "NoPants", json!(true)),
        ] {
            assert_eq!(runs(said), Some((key.into(), value)), "{said}");
        }
    }

    #[test]
    fn a_control_inside_a_sentence_changes_nothing() {
        for said in [
            "I like your hat",
            "what hat is that",
            "do you like my jacket on",
            "Don't take off my hat",
            "No, hat off",
            "hat off and jacket on",
            "hat off, jacket on",
            "should I turn on my hat",
            "glow",
            "hair style",
            "set glow to 1.5%",
            "set glow to -5%",
            "glow to 0.5",
            "yes",
            "stop",
            "wear hat",
            "put on ember",
            "",
        ] {
            assert_eq!(hear(said), Outcome::Nothing, "{said}");
        }
    }

    #[test]
    fn a_value_the_control_cannot_have_is_explained() {
        for said in ["set glow to 101%", "turn on glow", "set hair style to half", "hair style 256", "hat 50%"] {
            assert!(matches!(hear(said), Outcome::Explain(..)), "{said}: {:?}", hear(said));
        }
        let mut list = menu();
        list[0].value = Value::Null;
        assert!(matches!(interpret("toggle hat", &list, |_| None), Outcome::Explain(..)));
        assert!(matches!(interpret("hat off", &list, |_| None), Outcome::Change(..)));
    }

    #[test]
    fn what_is_not_certain_is_asked_about() {
        for (said, key, wish, learn) in [
            ("take off my jackit", "Jacket", Wish::Off, true),
            ("take off my jaket", "Jacket", Wish::Off, true),
            ("jaket on", "Jacket", Wish::On, true),
            ("Toggled jacket", "Jacket", Wish::Flip, false),
            ("Hat off?", "VF1_Hat", Wish::Off, false),
            ("set hair style to", "Style", Wish::Number(2), false),
        ] {
            let Outcome::Confirm(hit, teaches) = hear(said) else { panic!("{said}: {:?}", hear(said)) };
            assert_eq!((hit.key.as_str(), hit.wish, teaches), (key, wish, learn), "{said}");
        }
        // Another number, another direction or a short word is another name.
        for said in ["shirt 3 on", "bat off", "set glow to", "don't take off my jaket", "put on jaket"] {
            assert_eq!(hear(said), Outcome::Nothing, "{said}");
        }
        assert!(similar("unzip jacket", "zip jacket").is_none() && similar("left glove", "right glove").is_none());
        // Two that are as close leave nothing to offer.
        let twins = [control("a", "Jackets", "", json!(true)), control("b", "Jacketz", "", json!(true))];
        assert_eq!(interpret("jacketx off", &twins, |_| None), Outcome::Nothing);
    }

    #[test]
    fn a_confirmed_name_is_reused_on_its_control_only() {
        let saved = |key: &'static str, n| move |name: &str| (name == "jaket").then(|| (key.to_owned(), n));
        let list = menu();
        assert!(
            matches!(interpret("jaket on", &list, saved("Jacket", 2)), Outcome::Change(hit, true) if hit.key == "Jacket")
        );
        assert!(matches!(interpret("jaket on", &list, saved("Jacket", 1)), Outcome::Confirm(_, true)));
        // The slider has no “on”, so the old match is worth nothing here.
        assert!(!matches!(interpret("jaket on", &list, saved("Glow", 2)), Outcome::Change(..)));
        let other = |name: &str| (name == "hat").then(|| ("Gone".to_owned(), 2));
        assert!(matches!(interpret("hat on", &list, other), Outcome::Confirm(hit, true) if hit.key == "VF1_Hat"));
    }

    #[test]
    fn the_same_name_twice_is_settled_by_its_menu() {
        let list =
            [control("a", "Left", "Body › Hands", json!(true)), control("b", "Left", "Body › Feet", json!(true))];
        let Outcome::Choose(hits) = interpret("left off", &list, |_| None) else { panic!() };
        for reply in ["feet", "the feet one", "feet left", "two", "the second one"] {
            assert_eq!(pick(&hits, reply).map(|h| h.key.as_str()), Some("b"), "{reply}");
        }
        for reply in ["yes", "left", "head", "three"] {
            assert!(pick(&hits, reply).is_none(), "{reply}");
        }
        assert!(matches!(interpret("feet left off", &list, |_| None), Outcome::Change(hit, false) if hit.key == "b"));
        let saved = |_: &str| Some(("a".to_owned(), 2));
        assert!(matches!(interpret("left off", &list, saved), Outcome::Change(hit, true) if hit.key == "a"));
        // A style's number and a switch named after it are two meanings. Nothing chooses for the user.
        let list = [control("a", "Coat", "", json!(1)), control("b", "Coat 2", "", json!(true))];
        assert!(matches!(interpret("coat 2", &list, |_| None), Outcome::Explain(_, false)));
    }

    #[test]
    fn numbers_in_words_become_digits() {
        for (words, expected) in [
            ("jacket twenty one", "jacket 21"),
            ("one two", "1 2"),
            ("a hundred percent", "100 percent"),
            ("two hundred and five", "205"),
            ("one hundred and jacket", "100 and jacket"),
            ("a jacket", "a jacket"),
        ] {
            assert_eq!(folded(words), expected);
        }
    }

    #[test]
    fn only_a_whole_request_takes_the_last_change_back() {
        for words in ["undo", "switch back", "revert that", "hey claude undo that", "could you change it back"] {
            assert!(undo_request(words), "{words}");
        }
        for words in ["switch back to ember", "dont undo", "undo everything", "back", "turn it back on"] {
            assert!(!undo_request(words), "{words}");
        }
        assert_eq!(pronoun("could you turn it back on"), Some(Wish::On));
        assert_eq!(pronoun("take it off"), Some(Wish::Off));
        assert_eq!(pronoun("turn it up"), None);
        assert!(previous_avatar("go back to my previous avatar") && previous_avatar("wear the last avatar"));
        assert!(!previous_avatar("dont go back to my previous avatar") && !previous_avatar("what was my last avatar"));
    }
}
