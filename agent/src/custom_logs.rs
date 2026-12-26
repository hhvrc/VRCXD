//! The user's own game log lines (upstream issue #1974): rules in this PC's settings file say which
//! lines a world writes become game log events. The original has nothing like it. There are no rules
//! unless somebody writes them, and only the words a rule matched leave this PC.
//!
//! A rule names one world and a pattern of words. Words match whole and by case, beside each other
//! and anywhere in the message; `[#]` stands for any text up to the next space and `(min,max)` for
//! a number in that range, both ends included. A word holds at most one of the two, so a line is
//! matched without backtracking however a world writes it.
//!
//! VRChat does not mark which lines a world wrote. Only lines no built-in parser recognises are
//! looked at (`log_parser::parse_line`), and of those the ones that start as VRChat's own do are
//! left out.

use std::collections::HashMap;
use std::sync::Arc;

use chrono::{DateTime, Duration, Utc};
use serde::Deserialize;

use crate::proto::LogText;
use crate::proto::log_entry::Entry;

/// Starts every event a rule makes, so that none can pass for one of VRChat's.
const PREFIX: &str = "Custom: ";
const MAX_RULES: usize = 32;
const MAX_PATTERN_CHARS: usize = 200;
/// A pattern is mostly the text it looks for, not a way to send whole lines.
const MAX_ANY_WORDS: usize = 4;
/// Letters and digits one word without a placeholder must have.
const MIN_LITERAL: usize = 3;
const MAX_DELAY_SECONDS: u32 = 24 * 60 * 60;
/// Whole numbers up to here are exact in an `f64`, so a range's ends are too.
const MAX_BOUND: f64 = 1e15;
/// Longer messages are not looked at.
const MAX_MESSAGE_BYTES: usize = 4096;
const MAX_OUTPUT_CHARS: usize = 256;
/// Events of all rules together with one time. A second is sent in one batch (`live::batches`), so
/// a world that floods its log could otherwise make one of any size.
const MAX_PER_SECOND: u32 = 20;

/// How messages VRChat itself writes start, as seen in its logs: the tag in brackets, or the text.
const VRCHAT_TAGS: &[&str] = &[
    "API",
    "AVProVideo",
    "Always",
    "AssetBundleDownloadManager",
    "AvatarScalingSettings",
    "Behaviour",
    "DataCache",
    "EOSManager",
    "EconomyStoreManager",
    "Image Download",
    "LoadingScreenManager",
    "LoadingSequence",
    "ModerationManager",
    "MyInstance",
    "Network Processing",
    "NetworkProcessing",
    "Performance Stats",
    "PortalManager",
    "Purchasing",
    "SettingsManager",
    "SharingManager",
    "SteamManager",
    "StickersManager",
    "String Download",
    "TextureManagement",
    "UIColorPaletteManager",
    "UserInfoLogger",
    "VRC Camera",
    "VRCX",
    "VRCX-World",
    "Video Playback",
    "VrcLinkingAreaTracker",
    "WebsocketPipeline",
];
const VRCHAT_STARTS: &[&str] = &[
    "[Authentication",
    "Attempted to ",
    "Received Notification:",
    "Received location:",
    "Remove notification",
    "Removed player",
    "Saving Avatar",
    "Telemetry:",
    "User Authenticated:",
    "VP ",
    "VRCApplication:",
    "uSpeak",
];
/// Text no event may hold, in lower case: links, files, locations and what credentials look like.
const PRIVATE: &[&str] = &[
    ":/",
    ":\\",
    "/home/",
    "wrld_",
    "nonce(",
    "authcookie",
    "bearer",
    "password",
    "passwd",
    "secret",
    "token",
    "apikey",
    "api_key",
];
/// How a JSON web token starts; by case, as names such as "Heyjude" hold the letters.
const JWT_START: &str = "eyJ";

/// A rule as it is written in the settings file.
#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct RuleSettings {
    world: String,
    pattern: String,
    #[serde(default = "one_second")]
    delay_seconds: u32,
}

fn one_second() -> u32 {
    1
}

#[derive(Debug)]
enum Slot {
    Any,
    Number(f64, f64),
}

/// One word of a pattern; with a slot, the text on both sides of it.
#[derive(Debug)]
enum Word {
    Literal(String),
    Slot(String, Slot, String),
}

#[derive(Debug)]
struct Rule {
    world: String,
    words: Vec<Word>,
    delay: Duration,
}

/// The rules of the settings file that can be used.
#[derive(Debug, Default)]
pub struct Rules(Vec<Rule>);

impl Rules {
    /// Reads the settings file's `customLogs`. Also says what is wrong with the rules left out, by
    /// their number: a rule's text is the user's and stays out of the agent's log.
    pub fn read(value: &serde_json::Value) -> (Self, Vec<String>) {
        let mut problems = Vec::new();
        let list = match value {
            serde_json::Value::Null => &[][..],
            serde_json::Value::Array(list) => list,
            _ => {
                problems.push("customLogs is not a list".to_owned());
                &[]
            }
        };
        if list.len() > MAX_RULES {
            problems.push(format!("only the first {MAX_RULES} rules are used"));
        }
        let mut rules = Vec::new();
        for (i, item) in list.iter().take(MAX_RULES).enumerate() {
            match read_rule(item) {
                Ok(rule) => rules.push(rule),
                Err(problem) => problems.push(format!("rule {}: {problem}", i + 1)),
            }
        }
        (Self(rules), problems)
    }

    pub fn len(&self) -> usize {
        self.0.len()
    }
}

fn read_rule(item: &serde_json::Value) -> Result<Rule, String> {
    let settings =
        RuleSettings::deserialize(item).map_err(|_| "needs world and pattern, and may have a whole delaySeconds")?;
    let id = settings.world.strip_prefix("wrld_").unwrap_or_default();
    if id.is_empty() || !id.chars().all(|c| c.is_ascii_alphanumeric() || matches!(c, '-' | '_')) {
        return Err("world is not a world id (wrld_...)".into());
    }
    if settings.delay_seconds > MAX_DELAY_SECONDS {
        return Err(format!("delaySeconds is over {MAX_DELAY_SECONDS}"));
    }
    let words = read_pattern(&settings.pattern)?;
    Ok(Rule { world: settings.world, words, delay: Duration::seconds(settings.delay_seconds.into()) })
}

fn read_pattern(pattern: &str) -> Result<Vec<Word>, String> {
    if pattern.chars().count() > MAX_PATTERN_CHARS {
        return Err(format!("the pattern is over {MAX_PATTERN_CHARS} characters"));
    }
    let words = without_color_tags(pattern).split_whitespace().map(read_word).collect::<Result<Vec<_>, _>>()?;
    if words.iter().filter(|w| matches!(w, Word::Slot(_, Slot::Any, _))).count() > MAX_ANY_WORDS {
        return Err(format!("the pattern has more than {MAX_ANY_WORDS} [#]"));
    }
    let long = |s: &str| s.chars().filter(|c| c.is_alphanumeric()).count() >= MIN_LITERAL;
    if !words.iter().any(|w| matches!(w, Word::Literal(s) if long(s))) {
        return Err(format!("the pattern needs a word of {MIN_LITERAL} letters or more without a placeholder"));
    }
    Ok(words)
}

/// The first placeholder in a word: the text before it, what it takes and the text after it.
fn find_slot(word: &str) -> Result<Option<(&str, Slot, &str)>, String> {
    let any = word.find("[#]");
    for (at, _) in word.match_indices('(').take_while(|&(at, _)| any.is_none_or(|any| at < any)) {
        let Some((min, rest)) = word[at + 1..].split_once(',') else { continue };
        let Some(min) = number(min) else { continue };
        if rest.is_empty() {
            return Err("a (min,max) has a space in it".into());
        }
        let Some((max, after)) = rest.split_once(')') else { continue };
        let Some(max) = number(max) else { continue };
        if min > max || min.abs() > MAX_BOUND || max.abs() > MAX_BOUND {
            return Err("a (min,max) is the wrong way round or too large".into());
        }
        return Ok(Some((&word[..at], Slot::Number(min, max), after)));
    }
    Ok(any.map(|at| (&word[..at], Slot::Any, &word[at + 3..])))
}

fn read_word(word: &str) -> Result<Word, String> {
    let Some((before, slot, after)) = find_slot(word)? else { return Ok(Word::Literal(word.to_owned())) };
    if find_slot(after)?.is_some() {
        return Err("a word has more than one placeholder".into());
    }
    Ok(Word::Slot(before.to_owned(), slot, after.to_owned()))
}

/// A plain decimal number: Rust's own parser also takes `inf`, `NaN`, `1e5` and `+1`.
fn number(s: &str) -> Option<f64> {
    let digits = s.strip_prefix('-').unwrap_or(s);
    let plain = digits.bytes().all(|b| b.is_ascii_digit() || b == b'.')
        && digits.starts_with(|c: char| c.is_ascii_digit())
        && digits.ends_with(|c: char| c.is_ascii_digit());
    if plain { s.parse().ok() } else { None }
}

impl Word {
    fn matches(&self, word: &str) -> bool {
        match self {
            Word::Literal(literal) => literal == word,
            Word::Slot(before, slot, after) => word
                .strip_prefix(before.as_str())
                .and_then(|w| w.strip_suffix(after.as_str()))
                .is_some_and(|value| match slot {
                    Slot::Any => !value.is_empty(),
                    Slot::Number(min, max) => number(value).is_some_and(|n| (*min..=*max).contains(&n)),
                }),
        }
    }
}

/// The text without Unity's `<color=...>` and `</color>`, which worlds put around names and numbers.
fn without_color_tags(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut rest = text;
    while let Some(at) = rest.find('<') {
        let (before, tag) = rest.split_at(at);
        out.push_str(before);
        let is_color = tag.starts_with("<color=") || tag.starts_with("</color>");
        rest = match tag.find('>').filter(|_| is_color) {
            Some(end) => &tag[end + 1..],
            None => {
                out.push('<');
                &tag[1..]
            }
        };
    }
    out + rest
}

fn is_vrchats_own(msg: &str) -> bool {
    let tag = msg.strip_prefix('[').and_then(|m| m.split_once(']')).map(|(tag, _)| tag);
    tag.is_some_and(|tag| VRCHAT_TAGS.contains(&tag)) || VRCHAT_STARTS.iter().any(|start| msg.starts_with(start))
}

/// The matched words as they are sent; `None` when they hold what must not be.
fn output(words: &[&str]) -> Option<String> {
    let text: String = words.join(" ").chars().filter(|c| !c.is_control()).collect();
    let lower = text.to_lowercase();
    if text.contains(JWT_START) || PRIVATE.iter().any(|private| lower.contains(private)) {
        return None;
    }
    let mut chars = text.chars();
    let mut short: String = chars.by_ref().take(MAX_OUTPUT_CHARS).collect();
    if chars.next().is_some() {
        short.push('\u{2026}');
    }
    Some(format!("{PREFIX}{short}"))
}

/// The rules at work on one log file.
#[derive(Debug, Default, Clone)]
pub struct CustomLogs {
    rules: Arc<Rules>,
    /// The world the log says VRChat is in; empty between worlds.
    world: String,
    /// When each rule, by its place, last made an event.
    last: HashMap<usize, DateTime<Utc>>,
    /// The time of the newest event and how many had it.
    second: Option<(DateTime<Utc>, u32)>,
}

impl CustomLogs {
    pub fn new(rules: Arc<Rules>) -> Self {
        Self { rules, ..Self::default() }
    }

    /// Keeps the world VRChat is in. It is given every message, also those the server has already:
    /// for an agent restarted during a visit, the line that began it is before the resume point.
    pub fn follow(&mut self, msg: &str) {
        if self.rules.0.is_empty() {
            return;
        }
        if let Some(location) = msg.strip_prefix("[Behaviour] Joining ").filter(|l| l.starts_with("wrld_")) {
            self.world = location.split(':').next().unwrap_or_default().to_owned();
        } else if msg.starts_with("[Behaviour] OnLeftRoom") {
            self.world.clear();
        }
    }

    /// The event for a message no built-in parser recognised. The first rule that matches decides,
    /// so a line makes one event at most, and none while that rule's delay runs. Time is the log's
    /// own, so a log read late is thinned out the same as one read as it is written.
    pub fn event(&mut self, msg: &str, at: DateTime<Utc>) -> Option<Entry> {
        if msg.len() > MAX_MESSAGE_BYTES || !self.rules.0.iter().any(|rule| rule.world == self.world) {
            return None;
        }
        // Color tags must not hide how a message starts.
        let plain = without_color_tags(msg);
        if is_vrchats_own(plain.trim_start()) {
            return None;
        }
        let words: Vec<&str> = plain.split_whitespace().collect();
        let here = self.rules.0.iter().enumerate().filter(|(_, rule)| rule.world == self.world);
        let (index, delay, found) = here.into_iter().find_map(|(index, rule)| {
            let found = words
                .windows(rule.words.len())
                .find(|window| rule.words.iter().zip(*window).all(|(pattern, word)| pattern.matches(word)))?;
            Some((index, rule.delay, found))
        })?;
        if self.last.get(&index).is_some_and(|&last| last <= at && at < last + delay) {
            return None;
        }
        let text = output(found)?;
        let count = self.second.filter(|(second, _)| *second == at).map_or(0, |(_, count)| count);
        if count >= MAX_PER_SECOND {
            return None;
        }
        self.second = Some((at, count + 1));
        self.last.insert(index, at);
        Some(Entry::Event(LogText { text }))
    }
}

#[cfg(test)]
mod tests {
    use serde_json::json;

    use super::*;

    const WORLD: &str = "wrld_00000000-0000-0000-0000-000000000001";
    const DAMAGE: &str = "Player [#] Dealt (0,100) Damage to [#]";

    fn at(second: i64) -> DateTime<Utc> {
        DateTime::from_timestamp(1_800_000_000 + second, 0).unwrap()
    }

    fn logs(rules: serde_json::Value) -> CustomLogs {
        let (rules, problems) = Rules::read(&rules);
        assert!(problems.is_empty(), "{problems:?}");
        let mut logs = CustomLogs::new(Arc::new(rules));
        logs.follow(&format!("[Behaviour] Joining {WORLD}:123~region(eu)"));
        logs
    }

    fn rule(pattern: &str, delay: u32) -> serde_json::Value {
        json!([{ "world": WORLD, "pattern": pattern, "delaySeconds": delay }])
    }

    fn sent(logs: &mut CustomLogs, msg: &str, second: i64) -> Option<String> {
        logs.event(msg, at(second)).map(|entry| match entry {
            Entry::Event(text) => text.text,
            other => panic!("not an event: {other:?}"),
        })
    }

    fn matched(pattern: &str, msg: &str) -> Option<String> {
        sent(&mut logs(rule(pattern, 0)), msg, 0)
    }

    fn problem(rules: serde_json::Value) -> String {
        let (rules, problems) = Rules::read(&rules);
        assert_eq!((rules.len(), problems.len()), (0, 1), "{problems:?}");
        problems.into_iter().next().unwrap()
    }

    #[test]
    fn upstream_1974_the_requests_own_example() {
        let hit = Some("Custom: Player Ann Dealt 50 Damage to Bob".to_owned());
        assert_eq!(matched(DAMAGE, "Player Ann Dealt 50 Damage to Bob"), hit);
        // What stands around the match is neither looked at nor sent.
        assert_eq!(matched(DAMAGE, "[FISH] Player Ann Dealt 50 Damage to Bob the quick brown fox"), hit);
        assert_eq!(matched(DAMAGE, "Player <color=#ff0000>Ann</color> Dealt <color=red>50</color> Damage to Bob"), hit);
        for other in [
            "Player Ann Dealt 101 Damage to Bob",
            "Player Ann Dealt -1 Damage to Bob",
            "Player Ann Took 50 Damage to Bob",
            "Player Ann dealt 50 damage to Bob",
            "Player Ann Dealt 50 Damage to",
            "Player Ann Smith Dealt 50 Damage to Bob",
            "",
        ] {
            assert_eq!(matched(DAMAGE, other), None, "{other}");
        }
    }

    #[test]
    fn a_range_takes_both_its_ends_and_plain_numbers_only() {
        for (value, taken) in [
            ("-5", true),
            ("10", true),
            ("9.99", true),
            ("007", true),
            ("-5.1", false),
            ("10.01", false),
            ("+1", false),
            ("1e0", false),
            ("NaN", false),
            ("inf", false),
            ("1.", false),
            ("1.2.3", false),
            ("", false),
        ] {
            assert_eq!(matched("Score x(-5,10)!", &format!("Score x{value}!")).is_some(), taken, "{value}");
        }
    }

    #[test]
    fn a_name_may_stand_beside_other_text_in_its_word() {
        assert_eq!(matched("Caught <[#]>!", "Caught <Tuna>! wow"), Some("Custom: Caught <Tuna>!".into()));
        assert_eq!(matched("Caught <[#]>!", "Caught <>!"), None);
        assert_eq!(matched("Caught a[#]a", "Caught a"), None);
    }

    #[test]
    fn a_rule_works_in_its_own_world_only() {
        let mut logs = logs(rule("Round over", 0));
        assert!(sent(&mut logs, "Round over", 0).is_some());
        logs.follow("[Behaviour] OnLeftRoom");
        assert_eq!(sent(&mut logs, "Round over", 1), None);
        logs.follow("[Behaviour] Joining wrld_other:1");
        assert_eq!(sent(&mut logs, "Round over", 2), None);
        // The text in the middle of a message is not VRChat's.
        logs.follow(&format!("hello [Behaviour] Joining {WORLD}:1"));
        assert_eq!(sent(&mut logs, "Round over", 3), None);
    }

    #[test]
    fn each_rule_waits_out_its_own_delay() {
        let mut logs = logs(json!([
            { "world": WORLD, "pattern": "Hit [#]", "delaySeconds": 10 },
            { "world": WORLD, "pattern": "Miss [#]" },
        ]));
        assert!(sent(&mut logs, "Hit a", 0).is_some());
        assert_eq!(sent(&mut logs, "Hit b", 9), None);
        assert!(sent(&mut logs, "Miss a", 9).is_some());
        // One second when nothing is set.
        assert_eq!(sent(&mut logs, "Miss b", 9), None);
        assert!(sent(&mut logs, "Miss c", 10).is_some());
        // Counted from the event that was sent, not from the one held back.
        assert!(sent(&mut logs, "Hit c", 10).is_some());
    }

    #[test]
    fn a_flood_is_cut_off_within_its_second() {
        let mut logs = logs(rule("Hit [#]", 0));
        let count = (0..1000).filter(|i| sent(&mut logs, &format!("Hit {i}"), 0).is_some()).count();
        assert_eq!(count, MAX_PER_SECOND as usize);
        assert!(sent(&mut logs, "Hit again", 1).is_some());
    }

    #[test]
    fn vrchats_own_lines_are_never_matched() {
        for start in ["[Behaviour] ", "[Authentication - x] ", "[API] ", "Received Notification: ", "<color=red>[API] "]
        {
            assert_eq!(matched("Name [#]", &format!("{start}Name Ann")), None, "{start}");
        }
        assert!(matched("Name [#]", "[Boss Fight] Name Ann").is_some());
    }

    #[test]
    fn links_paths_locations_and_credentials_are_not_sent() {
        for value in [
            "https://example.com/x",
            r"C:\Users\ann",
            "/home/ann",
            "wrld_x:1~private(usr_x)",
            "authcookie_x",
            "Token=x",
            "eyJhbGciOi",
            // Past where the output is cut.
            &format!("{}token=x", "a".repeat(400)),
        ] {
            assert_eq!(matched("Loaded [#]", &format!("Loaded {value}")), None, "{value}");
        }
        assert!(matched("Loaded [#]", "Loaded Heyjude").is_some());
    }

    #[test]
    fn what_is_sent_is_short_and_without_control_characters() {
        let text = matched("Loaded [#]", &format!("Loaded \u{1b}{}", "\u{3042}".repeat(1000))).unwrap();
        assert_eq!(text.chars().count(), PREFIX.len() + MAX_OUTPUT_CHARS + 1);
        assert!(!text.contains('\u{1b}'));
        assert_eq!(matched("Loaded [#]", &format!("Loaded x {}", "a".repeat(MAX_MESSAGE_BYTES))), None);
    }

    #[test]
    fn a_rule_that_cannot_be_used_is_left_out_and_named_by_its_number() {
        for pattern in [
            "",
            "[#] [#]",
            "(0,100) hp",
            "Boss[#]",
            "Took (9,1) damage",
            "Took (0, 9) damage",
            "Health (0,9)/(0,9)",
            "Health [#][#]",
            "Say [#] [#] [#] [#] [#]",
            &"a".repeat(MAX_PATTERN_CHARS + 1),
        ] {
            let problem = problem(rule(pattern, 1));
            assert!(problem.starts_with("rule 1: "), "{pattern}: {problem}");
        }
        for bad in [
            json!({ "pattern": "Round over" }),
            json!({ "world": "", "pattern": "Round over" }),
            json!({ "world": "*", "pattern": "Round over" }),
            json!({ "world": WORLD, "pattern": "Round over", "delay": 5 }),
            json!({ "world": WORLD, "pattern": "Round over", "delaySeconds": -1 }),
            json!({ "world": WORLD, "pattern": "Round over", "delaySeconds": MAX_DELAY_SECONDS + 1 }),
            json!("Round over"),
        ] {
            problem(json!([bad]));
        }
        problem(json!({ "world": WORLD }));

        // The rules beside it still work, and no more than the limit are read.
        let good = json!({ "world": WORLD, "pattern": "Round (over)" });
        let (rules, problems) = Rules::read(&json!([good, 5]));
        assert_eq!((rules.len(), problems.len()), (1, 1));
        let (rules, problems) = Rules::read(&json!(vec![good; MAX_RULES + 1]));
        assert_eq!((rules.len(), problems.len()), (MAX_RULES, 1));
        assert_eq!(Rules::read(&serde_json::Value::Null).0.len(), 0);
    }
}
