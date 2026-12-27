//! What a transcript may do, decided without a model. A configured phrase said whole is a command. A
//! sentence that says not to do something, asks about it or holds more than one command is not.
use super::{Action, normalized, spoken, without_fillers};

#[derive(Debug, PartialEq)]
pub(super) enum Phrase {
    Unknown,
    /// It reads the same as phrases for different actions, so nothing may choose between them.
    Several,
    One(Action),
}

/// Text `spoken` is not certain of, compared letter for letter without the punctuation around it.
fn folded(s: &str) -> String {
    let edge = |c: char| c.is_whitespace() || c.is_ascii_punctuation() || "…。、！？¿¡«»“”„".contains(c);
    normalized(s.trim_matches(edge))
}

/// The configured phrase that was said, as the worker's `match` finds it: word for word, then without
/// fillers, then without spaces. Never a phrase inside a sentence.
pub(super) fn phrase(heard: &str, list: &[(String, Action)]) -> Phrase {
    let (said, exact) = spoken(heard);
    let core = without_fillers(&said);
    let whole = folded(heard);
    for stage in 0..3 {
        let mut found = list
            .iter()
            .filter(|(phrase, _)| {
                let (words, plain) = spoken(phrase);
                match stage {
                    0 if !exact || !plain => !whole.is_empty() && whole == folded(phrase),
                    _ if !exact || !plain => false,
                    0 => !said.is_empty() && said == words,
                    1 => !core.is_empty() && core == words,
                    _ => !core.is_empty() && core.concat() == words.concat(),
                }
            })
            .map(|(_, action)| action);
        if let Some(action) = found.next() {
            return if found.all(|other| other == action) { Phrase::One(action.clone()) } else { Phrase::Several };
        }
    }
    Phrase::Unknown
}

/// Whether the worker's own matcher could still find a phrase that `phrase` did not.
pub(super) fn uncertain(heard: &str, list: &[(String, Action)]) -> bool {
    !spoken(heard).1 || list.iter().any(|(phrase, _)| !spoken(phrase).1)
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) enum Refusal {
    Negated,
    Compound,
}
impl Refusal {
    pub(super) fn message(self) -> &'static str {
        match self {
            Self::Negated => "Okay. Nothing changed.",
            Self::Compound => "One command at a time, please. Nothing changed.",
        }
    }
}

const NEGATIONS: &[&str] = &[
    "not", "dont", "no", "nope", "never", "cannot", "cant", "wont", "didnt", "doesnt", "isnt", "arent", "shouldnt",
    "wouldnt", "couldnt", "without", "neither", "none", "nothing", "stop", "ikke", "ikkje", "aldri", "nei", "ingen",
    "uten",
];
const CONNECTORS: &[&str] =
    &["and", "then", "also", "plus", "but", "or", "og", "så", "deretter", "men", "eller", "after", "before"];
/// Words before the one that says what is asked for.
const LEADS: &[&[&str]] = &[
    &["can", "you"],
    &["could", "you"],
    &["would", "you"],
    &["will", "you"],
    &["cant", "you"],
    &["i", "want", "you", "to"],
    &["i", "want", "to"],
    &["i", "dont", "want", "you", "to"],
    &["i", "dont", "want", "to"],
    &["id", "like", "to"],
    &["i", "would", "like", "to"],
    &["lets"],
    &["just"],
    &["now"],
    &["go"],
    &["do", "not"],
    &["dont"],
    &["never"],
    &["not"],
    &["no"],
    &["nei"],
    &["ikke"],
    &["stop"],
];
/// The words a command starts with, in the forms the agent and the assistant know.
const ACTIONS: &[&str] = &[
    "join",
    "wear",
    "change",
    "switch",
    "swap",
    "launch",
    "start",
    "close",
    "quit",
    "exit",
    "save",
    "load",
    "put",
    "use",
    "undo",
    "confirm",
    "cancel",
    "open",
    "take",
    "turn",
    "remember",
    "forget",
    "mute",
    "unmute",
    "leave",
    "wearing",
    "joining",
    "switching",
    "changing",
    "bytt",
    "bruk",
    "lagre",
    "lukk",
    "åpne",
];
/// What else a second clause can ask for.
const REQUESTS: &[&str] =
    &["where", "who", "whos", "what", "whats", "when", "how", "tell", "show", "invite", "send", "say", "ask", "set"];

fn lead(mut words: &[String]) -> Option<&str> {
    loop {
        words = without_fillers(words);
        match LEADS.iter().find(|lead| words.len() >= lead.len() && words[..lead.len()].iter().eq(lead.iter())) {
            Some(lead) => words = &words[lead.len()..],
            None => return words.first().map(String::as_str),
        }
    }
}

/// Whether a sentence is about doing something, also when it says not to.
pub(super) fn orders(words: &str) -> bool {
    let words: Vec<_> = words.split_whitespace().map(str::to_owned).collect();
    lead(&words).is_some_and(|word| ACTIONS.contains(&word))
}

/// Why a transcript that is no configured phrase must not become an action. It knows no names: one can
/// hold “not” or “and”, so a caller may still accept a full name.
pub(super) fn refusal(heard: &str) -> Option<Refusal> {
    let text = format!(" {} ", spoken(heard).0.join(" "));
    // The name of a setting, not a negation.
    let text = text.replace(" do not disturb ", " dnd ").replace(" dont disturb ", " dnd ");
    if text.split(' ').any(|word| NEGATIONS.contains(&word)) {
        return Some(Refusal::Negated);
    }
    let (mut actions, mut clauses) = (0, 0);
    for part in heard.split(['.', ',', ';', ':', '!', '?', '&', '+', '…', '\n']) {
        let words = spoken(part).0;
        for clause in words.split(|word| CONNECTORS.contains(&word.as_str())) {
            let Some(word) = lead(clause) else { continue };
            let action = ACTIONS.contains(&word);
            actions += usize::from(action);
            clauses += usize::from(action || REQUESTS.contains(&word));
        }
    }
    (actions > 0 && clauses > 1).then_some(Refusal::Compound)
}

/// “Can I join Alex later?” asks about joining. It must never join anyone.
pub(super) fn asks_about_an_action(words: &str) -> bool {
    ["can i ", "could i ", "should i ", "may i ", "will i ", "did i ", "am i ", "what if i ", "kan jeg "]
        .iter()
        .find_map(|start| words.strip_prefix(start))
        .is_some_and(orders)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn list(phrases: &[(&str, &str)]) -> Vec<(String, Action)> {
        phrases.iter().map(|(phrase, name)| ((*phrase).to_owned(), Action::Load((*name).to_owned()))).collect()
    }
    fn one(name: &str) -> Phrase {
        Phrase::One(Action::Load(name.into()))
    }

    #[test]
    fn a_phrase_is_found_as_the_worker_finds_it_and_never_inside_a_sentence() {
        let known = list(&[("wear Ember", "ember"), ("switch to Ember", "ember"), ("friend list", "list")]);
        for heard in ["Wear Ember.", "wear ember", "Okay, wear Ember, please!", "wear em ber", "ＷＥＡＲ ember"] {
            assert_eq!(phrase(heard, &known), one("ember"), "{heard}");
        }
        assert_eq!(phrase("friendlist", &known), one("list"));
        for heard in ["don't wear Ember", "wear Ember now", "wear", "", "...", "please", "wear Ember and Ruby"] {
            assert_eq!(phrase(heard, &known), Phrase::Unknown, "{heard}");
        }
        // The same words for one action are no choice. For two they are, and nobody makes it.
        assert_eq!(phrase("a b", &list(&[("a b", "x"), ("a, b", "x")])), one("x"));
        assert_eq!(phrase("a b", &list(&[("a b", "x"), ("a, b", "y")])), Phrase::Several);
    }

    #[test]
    fn a_phrase_in_other_letters_is_only_found_letter_for_letter() {
        let known = list(&[("Начать", "x"), ("wear ember™", "y")]);
        assert_eq!(phrase("начать!", &known), one("x"));
        assert_eq!(phrase("wear ember", &known), Phrase::Unknown);
        assert!(uncertain("wear ember", &known) && uncertain("начать", &[]));
        assert!(!uncertain("bruk glød", &list(&[("wear Blåbær", "x")])));
    }

    #[test]
    fn negated_and_compound_sentences_are_refused() {
        for heard in [
            "Don't switch",
            "don’t wear Ember",
            "Do not join Alex.",
            "wear Ember, no, not that",
            "never close VRChat",
            "Ikke bytt til Ember",
            "don't turn on do not disturb",
            "stop wearing Ember",
            "can't you join Alex",
        ] {
            assert_eq!(refusal(heard), Some(Refusal::Negated), "{heard}");
        }
        for heard in [
            "wear Ember and join Alex",
            "Wear Ember. Join Alex.",
            "wear Ember, then close VRChat",
            "join Alex & wear Ember",
            "wear Ember and tell me who's online",
            "who is online and can you join Alex",
            "where Ember and join Alex",
        ] {
            assert_eq!(refusal(heard), Some(Refusal::Compound), "{heard}");
        }
        for heard in [
            "wear Ember",
            "Hey, wear Ember, please.",
            "Could you join my friend Alex?",
            "wear Salt and Pepper",
            "turn on do not disturb",
            "I'm cold, wear Ember",
            "who is online and what are they doing",
        ] {
            assert_eq!(refusal(heard), None, "{heard}");
        }
    }

    #[test]
    fn asking_about_an_action_is_not_ordering_it() {
        for words in ["can i join alex later", "should i wear ember", "what if i switch to ember"] {
            assert!(asks_about_an_action(words), "{words}");
        }
        for words in ["can you join alex", "join alex", "can i ask something", "can i"] {
            assert!(!asks_about_an_action(words), "{words}");
        }
        assert!(orders("dont switch") && orders("i dont want to join alex") && orders("wear ember"));
        assert!(!orders("i dont like mondays") && !orders("who is online") && !orders(""));
    }
}
