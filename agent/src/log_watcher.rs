//! Tails VRChat's `output_log_*.txt` files and parses their new complete lines. A port of the Qt
//! app's `log_watcher.cpp`: oldest file first, complete lines only (a partial one is read again once
//! VRChat finishes it), a file shorter than what was read starts over, and files last written before
//! the server's resume point are skipped.
//!
//! Unlike the Qt app and the original, which read every file on every pass, one file is followed at
//! a time and the next is opened only when the followed one has ended. The server keeps one account
//! and one instance per PC, so with two VRChat clients running, lines taken from both logs in turn
//! made that account and instance flip between the two. The second client's log is sent whole once
//! the first client's has ended.
//!
//! Sizes come from `std::fs::metadata`, which on Windows asks the open file rather than the folder
//! listing, so a log VRChat still holds open shows its real length.

use std::collections::HashMap;
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::SystemTime;

use chrono::{DateTime, Duration, Utc};
use tracing::warn;

use crate::custom_logs::{CustomLogs, Rules};
use crate::log_parser::{LogContext, is_quit_line, parse_line};
use crate::proto::LogEntry;

/// A followed file is left only once nothing was written to it for this long: VRChat still writes
/// a few lines after the one that says it quits.
const SETTLED: Duration = Duration::seconds(2);
/// Where nothing better says whether a log's VRChat still runs (see `ended`), a log not written to
/// for this long is taken as finished. A running VRChat is rarely silent for that long, and if it
/// was, its later lines are still sent, after the log followed in its place.
const SILENT: Duration = Duration::minutes(5);

#[derive(Debug, Default)]
struct FileState {
    length: u64,
    position: u64,
    waiting_for_complete_line: bool,
    /// The file said VRChat quits, or was read to its end while no VRChat ran.
    ended: bool,
    ctx: LogContext,
}

struct LogFile {
    name: String,
    path: PathBuf,
    length: u64,
    modified: DateTime<Utc>,
    created: SystemTime,
}

pub struct LogWatcher {
    dir: PathBuf,
    till: DateTime<Utc>,
    files: HashMap<String, FileState>,
    /// The file being followed.
    current: Option<String>,
    caught_up: bool,
    custom_logs: Arc<Rules>,
}

/// Whether the file has bytes the watcher has not looked at.
fn unread(states: &HashMap<String, FileState>, file: &LogFile) -> bool {
    match states.get(&file.name) {
        Some(s) => s.length != file.length || !(s.position >= file.length || s.waiting_for_complete_line),
        None => file.length > 0,
    }
}

/// Whether the VRChat that wrote this fully read file is done with it. In the order asked: the file
/// says so; no VRChat runs on this PC; on Windows, the file opens with no sharing, which it does
/// not while VRChat holds it (a crashed or killed VRChat writes no quit line); elsewhere, where
/// that cannot be asked, it has been silent for a long time.
fn ended(file: &LogFile, state: &FileState, game_running: bool, now: DateTime<Utc>) -> bool {
    let silent = now - file.modified;
    let closed = state.ended
        || !game_running
        || if cfg!(windows) { crate::platform::is_file_unlocked(&file.path) } else { silent >= SILENT };
    closed && silent >= SETTLED
}

/// Whether this is a name VRChat gives a log, `output_log_2025-01-01_00-00-00.txt`. A copy somebody
/// left beside it (`output_log_2025-01-01_00-00-00 - Copy.txt`, `output_log_old.txt`) is not read:
/// its lines would be sent a second time under another file name.
fn is_log_name(name: &str) -> bool {
    const SHAPE: &[u8] = b"0000-00-00_00-00-00";
    let Some(stamp) = name.strip_prefix("output_log_").and_then(|n| n.strip_suffix(".txt")) else { return false };
    stamp.len() == SHAPE.len()
        && stamp.bytes().zip(SHAPE).all(|(c, &shape)| if shape == b'0' { c.is_ascii_digit() } else { c == shape })
}

fn list_log_files(dir: &Path) -> Vec<LogFile> {
    let Ok(entries) = std::fs::read_dir(dir) else { return Vec::new() };
    let mut files: Vec<LogFile> = entries
        .filter_map(Result::ok)
        .filter_map(|entry| {
            let name = entry.file_name().into_string().ok()?;
            if !is_log_name(&name) {
                return None;
            }
            let path = entry.path();
            let meta = std::fs::metadata(&path).ok().filter(|m| m.is_file())?;
            let modified = meta.modified().ok()?;
            Some(LogFile {
                name,
                length: meta.len(),
                modified: modified.into(),
                // Creation time isn't on every filesystem.
                created: meta.created().unwrap_or(modified),
                path,
            })
        })
        .collect();
    // The name carries the second VRChat started, which settles two files created in one tick of
    // the filesystem's clock.
    files.sort_by(|a, b| a.created.cmp(&b.created).then_with(|| a.name.cmp(&b.name)));
    files
}

/// Appends the entries of the complete lines after `state.position`, reading at most about
/// `remaining` bytes (a line longer than that is still read whole).
fn read_new_lines(
    file: &LogFile,
    state: &mut FileState,
    till: DateTime<Utc>,
    out: &mut Vec<LogEntry>,
    remaining: &mut u64,
) {
    let mut f = match File::open(&file.path) {
        Ok(f) => f,
        Err(e) => {
            warn!("failed to open {}: {e}", file.path.display());
            return;
        }
    };
    if f.seek(SeekFrom::Start(state.position)).is_err() {
        return;
    }
    let now = Utc::now();
    state.waiting_for_complete_line = false;
    let mut buf = Vec::new();
    let mut chunk = vec![0u8; 64 * 1024];
    let mut start = 0;
    while *remaining > 0 {
        let n = match f.read(&mut chunk) {
            Ok(0) => break,
            Ok(n) => n,
            Err(e) => {
                warn!("failed to read {}: {e}", file.path.display());
                break;
            }
        };
        buf.extend_from_slice(&chunk[..n]);
        while let Some(nl) = buf[start..].iter().position(|&b| b == b'\n') {
            let end = start + nl + 1;
            let raw = &buf[start..end];
            start = end;
            *remaining = remaining.saturating_sub(raw.len() as u64);
            state.position += raw.len() as u64;
            let line = String::from_utf8_lossy(raw);
            let line = line.trim_end_matches(['\n', '\r']);
            if line.is_empty() {
                continue;
            }
            state.ended |= is_quit_line(line);
            if let Some((dt, entry)) = parse_line(&mut state.ctx, line, till, now) {
                out.push(LogEntry {
                    created_at: Some(prost_types::Timestamp { seconds: dt.timestamp(), nanos: 0 }),
                    file_name: file.name.clone(),
                    entry: Some(entry),
                });
            }
            if *remaining == 0 {
                return;
            }
        }
    }
    // Bytes after the last newline are a line VRChat is still writing.
    if start < buf.len() {
        state.waiting_for_complete_line = true;
    }
}

impl LogWatcher {
    /// Lines at or before `till` are skipped: pass the newest entry the server already has.
    pub fn new(dir: PathBuf, till: DateTime<Utc>) -> Self {
        Self { dir, till, files: HashMap::new(), current: None, caught_up: false, custom_logs: Arc::default() }
    }

    /// Also sends the lines the user's own rules match.
    pub fn with_custom_logs(self, rules: Rules) -> Self {
        Self { custom_logs: Arc::new(rules), ..self }
    }

    /// Whether the last poll read everything it may read now: the followed file to its end. Other
    /// files may be waiting for that one to end.
    pub fn caught_up(&self) -> bool {
        self.caught_up
    }

    /// Reads what was appended to the followed file since the last call and, when that file has
    /// ended, goes on with the oldest file that has something unread. `game_running` is whether any
    /// VRChat runs on this PC.
    pub fn poll(&mut self, max_bytes: u64, game_running: bool) -> Vec<LogEntry> {
        self.poll_at(max_bytes, game_running, Utc::now())
    }

    fn poll_at(&mut self, max_bytes: u64, game_running: bool, now: DateTime<Utc>) -> Vec<LogEntry> {
        let mut entries = Vec::new();
        let mut remaining = max_bytes;
        if remaining == 0 {
            return entries;
        }
        let mut files = list_log_files(&self.dir);
        self.files.retain(|name, _| files.iter().any(|f| &f.name == name));
        files.retain(|f| f.modified >= self.till);
        for file in &files {
            if self.files.get(&file.name).is_some_and(|s| file.length < s.position) {
                // Truncated or replaced: start over.
                self.files.remove(&file.name);
            }
        }

        self.caught_up = loop {
            // The followed file, else the one that became active first of those with unread lines.
            let followed = self.current.as_ref().and_then(|name| files.iter().find(|f| &f.name == name));
            let Some(file) = followed.or_else(|| files.iter().find(|f| unread(&self.files, f))) else { break true };
            self.current = Some(file.name.clone());
            let read = unread(&self.files, file);
            let state = self.files.entry(file.name.clone()).or_insert_with(|| FileState {
                ctx: LogContext::with_custom_logs(CustomLogs::new(self.custom_logs.clone())),
                ..FileState::default()
            });
            if read {
                state.length = file.length;
                read_new_lines(file, state, self.till, &mut entries, &mut remaining);
            }
            if !(state.position >= file.length || state.waiting_for_complete_line) {
                break false;
            }
            // With no VRChat running nothing writes it any more, whatever runs when the next
            // file turns up.
            state.ended |= !game_running;
            let waiting = files.iter().any(|f| f.name != file.name && unread(&self.files, f));
            if !waiting || !ended(file, &self.files[&file.name], game_running, now) {
                break true;
            }
            self.current = None;
        };
        entries
    }
}

#[cfg(test)]
mod tests {
    //! The Qt app's `test_log_watcher.cpp`.
    use std::io::Write;

    use super::*;
    use crate::proto::log_entry::Entry;

    fn append(path: &Path, text: &str) {
        std::fs::OpenOptions::new().create(true).append(true).open(path).unwrap().write_all(text.as_bytes()).unwrap();
    }

    #[test]
    fn tails_complete_lines_across_polls() {
        let dir = tempfile::tempdir().unwrap();
        let log = dir.path().join("output_log_2025-01-01_00-00-00.txt");
        File::create(&log).unwrap();
        // Only output_log_<date>_<time>.txt is VRChat's.
        for other in ["unrelated.txt", "output_log_2025-01-01_00-00-00 - Copy.txt", "output_log_old.txt"] {
            append(&dir.path().join(other), "2021.06.23 12:02:56 Log        -  VR Disabled\n");
        }

        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH);
        assert!(watcher.poll(u64::MAX, true).is_empty());

        append(
            &log,
            "2021.06.23 12:02:56 Log        -  [Behaviour] Entering Room: Home\r\n\
             2021.06.23 12:02:57 Log        -  [Behaviour] Joining wrld_x:1\r\n\
             2021.06.23 12:02:58 Log        -  VR Dis",
        );
        let entries = watcher.poll(u64::MAX, true);
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].file_name, "output_log_2025-01-01_00-00-00.txt");
        assert!(
            matches!(&entries[0].entry, Some(Entry::Location(l)) if l.world_name == "Home" && l.location == "wrld_x:1")
        );
        assert!(watcher.caught_up());

        // The partial line is picked up once it's finished, not dropped or halved.
        append(&log, "abled\n");
        let entries = watcher.poll(u64::MAX, true);
        assert_eq!(entries.len(), 1);
        assert!(matches!(entries[0].entry, Some(Entry::DesktopMode(_))));
        assert!(watcher.poll(u64::MAX, true).is_empty());
    }

    #[test]
    fn only_vrchats_own_log_names_are_read() {
        assert!(is_log_name("output_log_2025-01-01_00-00-00.txt"));
        for other in [
            "output_log_2025-01-01_00-00-00 - Copy.txt",
            "output_log_2025-01-01_00-00-00.txt.bak",
            "output_log_2025-01-01_00-00-0x.txt",
            "output_log_2025-01-01 00-00-00.txt",
            "output_log_.txt",
            "output_log_\u{0661}025-01-01_00-00-00.txt",
            "Player.log",
        ] {
            assert!(!is_log_name(other), "{other}");
        }
    }

    #[test]
    fn restarts_when_a_file_is_truncated() {
        let dir = tempfile::tempdir().unwrap();
        let log = dir.path().join("output_log_2025-01-02_00-00-00.txt");
        File::create(&log).unwrap();
        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH);
        append(
            &log,
            "2021.06.23 12:02:56 Log        -  [Behaviour] Entering Room: Home\r\n\
             2021.06.23 12:02:57 Log        -  [Behaviour] Joining wrld_x:1\r\n\
             2021.06.23 12:02:58 Log        -  [Behaviour] OnPlayerJoined Bob (usr_bob)\r\n",
        );
        assert_eq!(watcher.poll(u64::MAX, true).len(), 2);

        // Rewritten shorter than what was read: the only truncation signal there is.
        File::create(&log).unwrap();
        append(
            &log,
            "2021.06.23 13:00:00 Log        -  [Behaviour] Entering Room: Other\r\n\
             2021.06.23 13:00:01 Log        -  [Behaviour] Joining wrld_y:2\r\n",
        );
        let entries = watcher.poll(u64::MAX, true);
        assert_eq!(entries.len(), 1);
        assert!(
            matches!(&entries[0].entry, Some(Entry::Location(l)) if l.world_name == "Other" && l.location == "wrld_y:2")
        );
    }

    /// A log as a running VRChat has it: held open for writing.
    fn live(path: &Path) -> File {
        std::fs::OpenOptions::new().create(true).append(true).open(path).unwrap()
    }

    fn joined(second: u32, name: &str) -> String {
        format!("2021.06.23 12:02:{second:02} Log        -  [Behaviour] OnPlayerJoined {name}\r\n")
    }

    const QUIT: &str = "2021.06.23 12:03:00 Log        -  VRCApplication: HandleApplicationQuit at 60.5\r\n";

    /// Which file each entry came from, by the file name's last digit.
    fn sources(entries: &[LogEntry]) -> String {
        entries.iter().map(|e| e.file_name.trim_end_matches(".txt").chars().last().unwrap()).collect()
    }

    // With two VRChats running, who joined in one was listed in the instance of the other.
    #[test]
    fn upstream_1989_two_logs_growing_at_once_are_sent_one_after_the_other() {
        let dir = tempfile::tempdir().unwrap();
        let mut first = live(&dir.path().join("output_log_2025-01-04_00-00-01.txt"));
        let mut second = live(&dir.path().join("output_log_2025-01-04_00-00-02.txt"));
        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH);

        first.write_all(joined(1, "a").as_bytes()).unwrap();
        second.write_all(joined(1, "b").as_bytes()).unwrap();
        assert_eq!(sources(&watcher.poll(u64::MAX, true)), "1");
        // Caught up with the file it follows, though the other one waits.
        assert!(watcher.caught_up());

        second.write_all(joined(2, "c").as_bytes()).unwrap();
        first.write_all(joined(3, "d").as_bytes()).unwrap();
        assert_eq!(sources(&watcher.poll(u64::MAX, true)), "1");
        assert!(watcher.poll(u64::MAX, true).is_empty());

        // The first client quits: its log is finished, and the second client's log follows whole,
        // from its first line, once the first has been quiet for a moment.
        first.write_all(QUIT.as_bytes()).unwrap();
        assert_eq!(sources(&watcher.poll(u64::MAX, true)), "1");
        let entries = watcher.poll_at(u64::MAX, true, Utc::now() + Duration::seconds(10));
        assert_eq!(sources(&entries), "22");
        assert!(matches!(&entries[0].entry, Some(Entry::PlayerJoined(p)) if p.display_name == "b"));

        second.write_all(joined(4, "e").as_bytes()).unwrap();
        assert_eq!(sources(&watcher.poll(u64::MAX, true)), "2");
    }

    #[test]
    fn a_log_whose_vrchat_is_gone_hands_over_and_loses_nothing() {
        let dir = tempfile::tempdir().unwrap();
        let first_path = dir.path().join("output_log_2025-01-05_00-00-01.txt");
        let mut first = live(&first_path);
        let mut second = live(&dir.path().join("output_log_2025-01-05_00-00-02.txt"));
        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH);
        first.write_all(joined(1, "a").as_bytes()).unwrap();
        second.write_all(joined(1, "b").as_bytes()).unwrap();
        assert_eq!(sources(&watcher.poll(u64::MAX, true)), "1");

        // The first client crashed: no quit line, but nothing holds or writes its log any more.
        drop(first);
        assert_eq!(sources(&watcher.poll_at(u64::MAX, true, Utc::now() + SILENT)), "2");

        // Lines that still reach the log that was left wait for the followed one to end.
        append(&first_path, &joined(5, "late"));
        second.write_all(joined(6, "c").as_bytes()).unwrap();
        assert_eq!(sources(&watcher.poll(u64::MAX, true)), "2");
        assert!(watcher.poll(u64::MAX, true).is_empty());
        second.write_all(QUIT.as_bytes()).unwrap();
        let later = Utc::now() + Duration::seconds(10);
        assert_eq!(sources(&watcher.poll_at(u64::MAX, true, later)), "21");
        assert!(watcher.caught_up());
    }

    #[test]
    fn with_no_vrchat_running_every_log_is_finished() {
        let dir = tempfile::tempdir().unwrap();
        let mut first = live(&dir.path().join("output_log_2025-01-06_00-00-01.txt"));
        let mut second = live(&dir.path().join("output_log_2025-01-06_00-00-02.txt"));
        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH);
        first.write_all(joined(1, "a").as_bytes()).unwrap();
        second.write_all(joined(1, "b").as_bytes()).unwrap();
        assert_eq!(sources(&watcher.poll(u64::MAX, true)), "1");
        assert_eq!(sources(&watcher.poll_at(u64::MAX, false, Utc::now() + Duration::seconds(10))), "2");
    }

    #[test]
    fn history_is_sent_file_by_file_before_the_log_being_written() {
        let dir = tempfile::tempdir().unwrap();
        let old = SystemTime::now() - std::time::Duration::from_secs(3600);
        // A session that quit and one that crashed, both long over.
        for (name, text) in [("1", [joined(1, "a"), QUIT.into()].concat()), ("2", joined(2, "b"))] {
            let mut file = live(&dir.path().join(format!("output_log_2025-01-07_00-00-0{name}.txt")));
            file.write_all(text.as_bytes()).unwrap();
            file.set_modified(old).unwrap();
        }
        let mut third = live(&dir.path().join("output_log_2025-01-07_00-00-03.txt"));
        let mut fourth = live(&dir.path().join("output_log_2025-01-07_00-00-04.txt"));
        third.write_all(joined(3, "c").as_bytes()).unwrap();
        fourth.write_all(joined(3, "d").as_bytes()).unwrap();

        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH);
        // A byte budget in the middle of the first file does not let the second one in early.
        let mut entries = watcher.poll(joined(1, "a").len() as u64, true);
        assert!(!watcher.caught_up());
        entries.extend(watcher.poll(u64::MAX, true));
        assert_eq!(sources(&entries), "1123");
        assert!(watcher.caught_up());
    }

    #[test]
    fn a_single_client_goes_from_one_session_to_the_next() {
        let dir = tempfile::tempdir().unwrap();
        let mut first = live(&dir.path().join("output_log_2025-01-08_00-00-01.txt"));
        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH);
        first.write_all([joined(1, "a"), QUIT.into()].concat().as_bytes()).unwrap();
        assert_eq!(sources(&watcher.poll(u64::MAX, true)), "11");
        drop(first);

        let mut second = live(&dir.path().join("output_log_2025-01-08_00-00-02.txt"));
        second.write_all(joined(1, "b").as_bytes()).unwrap();
        assert_eq!(sources(&watcher.poll_at(u64::MAX, true, Utc::now() + Duration::seconds(10))), "2");
        second.write_all(joined(2, "c").as_bytes()).unwrap();
        assert_eq!(sources(&watcher.poll(u64::MAX, true)), "2");
    }

    #[test]
    fn upstream_1974_custom_rules_send_only_what_they_match_and_leave_the_built_in_events() {
        let dir = tempfile::tempdir().unwrap();
        let line = |second: u32, what: &str| format!("2021.06.23 12:02:{second:02} Log        -  {what}\r\n");
        append(
            &dir.path().join("output_log_2025-01-11_00-00-00.txt"),
            &[
                line(1, "[Behaviour] Joining wrld_fish:1~region(eu)"),
                line(2, "Caught Tuna"),
                line(3, "[Behaviour] OnPlayerJoined Caught Ann"),
                line(4, "User Ann added URL https://example.com/ Caught Ann"),
                line(5, "[Fish] Caught Salmon in the pond"),
                line(6, "Sold Salmon"),
                line(7, "[Behaviour] Joining wrld_other:1"),
                line(8, "Caught Cod"),
            ]
            .concat(),
        );
        let rules = serde_json::json!([{ "world": "wrld_fish", "pattern": "Caught [#]" }]);
        let watch = |till| {
            LogWatcher::new(dir.path().into(), till).with_custom_logs(Rules::read(&rules).0).poll(u64::MAX, true)
        };
        let customs = |entries: &[LogEntry]| -> Vec<String> {
            entries
                .iter()
                .filter_map(|e| match &e.entry {
                    Some(Entry::Event(t)) => Some(t.text.clone()),
                    _ => None,
                })
                .collect()
        };

        let all = watch(DateTime::UNIX_EPOCH);
        assert_eq!(customs(&all), ["Custom: Caught Tuna", "Custom: Caught Salmon"]);
        // Without rules the same entries are sent but for those two.
        let without = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH).poll(u64::MAX, true);
        let others: Vec<_> = all.iter().filter(|e| !matches!(e.entry, Some(Entry::Event(_)))).cloned().collect();
        assert_eq!(without, others);
        assert_eq!(without.len(), 4);

        // An agent restarted during the visit still knows the world from before its resume point.
        let stored = all.iter().find(|e| matches!(e.entry, Some(Entry::Event(_)))).unwrap().created_at.unwrap();
        let after = watch(DateTime::from_timestamp(stored.seconds, 0).unwrap());
        assert_eq!(customs(&after), ["Custom: Caught Salmon"]);
    }

    #[test]
    fn a_byte_budget_stops_between_lines_and_resumes() {
        let dir = tempfile::tempdir().unwrap();
        let log = dir.path().join("output_log_2025-01-03_00-00-00.txt");
        let line = "2021.06.23 12:02:56 Log        -  [Behaviour] OnPlayerJoined Bob (usr_bob)\n";
        append(&log, &line.repeat(10));
        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH);
        assert_eq!(watcher.poll(line.len() as u64 * 3, true).len(), 3);
        assert!(!watcher.caught_up());
        assert_eq!(watcher.poll(u64::MAX, true).len(), 7);
        assert!(watcher.caught_up());
    }

    // The game log stopped showing instances, joins and leaves after VRChat put "[Behaviour]" into
    // those lines.
    #[test]
    fn upstream_142_144_145_the_bracketed_location_and_player_lines_reach_the_game_log() {
        let dir = tempfile::tempdir().unwrap();
        let line =
            |second: u32, what: &str| format!("2021.02.04 20:50:{second:02} Log        -  [Behaviour] {what}\r\n");
        append(
            &dir.path().join("output_log_2021-02-04_20-50-00.txt"),
            &[
                line(1, "Entering Room: Japan Shrine"),
                line(2, "Joining wrld_a:1"),
                line(3, "OnPlayerJoined Bee"),
                line(4, "OnPlayerLeft Bee"),
            ]
            .concat(),
        );

        let entries = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH).poll(u64::MAX, true);

        let read: Vec<_> = entries.iter().filter_map(|e| e.entry.as_ref()).collect();
        assert!(
            matches!(
                read[..],
                [Entry::Location(at), Entry::PlayerJoined(joined), Entry::PlayerLeft(left)]
                    if at.location == "wrld_a:1"
                        && at.world_name == "Japan Shrine"
                        && joined.display_name == "Bee"
                        && left.display_name == "Bee"
            ),
            "{read:?}"
        );
    }

    // A world with a name thousands of characters long closed the app while it read the log.
    #[test]
    fn upstream_72_a_world_name_of_many_thousands_of_characters_is_read_whole() {
        let dir = tempfile::tempdir().unwrap();
        // Longer than what the watcher reads at a time.
        let name = "\u{3042}a".repeat(50_000);
        let log = dir.path().join("output_log_2020-09-01_12-00-00.txt");
        append(
            &log,
            &format!(
                "2020.09.01 12:00:00 Log        -  [Behaviour] Entering Room: {name}\r\n\
                 2020.09.01 12:00:01 Log        -  [Behaviour] Joining wrld_long:1\r\n"
            ),
        );
        append(&log, &joined(2, "after"));

        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH);
        let entries = watcher.poll(u64::MAX, true);

        assert_eq!(entries.len(), 2);
        assert!(matches!(&entries[0].entry, Some(Entry::Location(l)) if l.world_name == name));
        assert!(matches!(&entries[1].entry, Some(Entry::PlayerJoined(p)) if p.display_name == "after"));
        assert!(watcher.caught_up());
    }

    // VRChat keeps its old logs, hundreds of megabytes of them, and every refresh of the game log
    // went through all of them again.
    #[test]
    fn upstream_133_logs_from_before_what_the_server_has_are_not_read_again() {
        let dir = tempfile::tempdir().unwrap();
        // Lines newer than what the server has, so that only the file's age can keep them out.
        let now = chrono::Local::now().format("%Y.%m.%d %H:%M:%S");
        let line = |name: &str| format!("{now} Log        -  [Behaviour] OnPlayerJoined {name}\r\n");
        let mut old = live(&dir.path().join("output_log_2025-01-10_00-00-01.txt"));
        old.write_all(line("old").as_bytes()).unwrap();
        old.set_modified(SystemTime::now() - std::time::Duration::from_secs(7 * 24 * 3600)).unwrap();
        append(&dir.path().join("output_log_2025-01-10_00-00-02.txt"), &line("new"));

        let mut watcher = LogWatcher::new(dir.path().into(), Utc::now() - Duration::days(1));
        let entries = watcher.poll(u64::MAX, true);

        assert!(
            matches!(&entries[..], [e] if matches!(&e.entry, Some(Entry::PlayerJoined(p)) if p.display_name == "new")),
            "{entries:?}"
        );
        assert!(watcher.poll(u64::MAX, true).is_empty(), "what was read is not read again");
    }

    // The app crashed at once when VRChat's log folder was a link to a drive that was not there. It
    // waits for the folder, and goes on when it is back.
    #[test]
    fn upstream_781_a_log_folder_behind_a_broken_link_is_waited_for() {
        let dir = tempfile::tempdir().unwrap();
        let (drive, link) = (dir.path().join("drive"), dir.path().join("VRChat"));
        #[cfg(unix)]
        let linked = std::os::unix::fs::symlink(&drive, &link).is_ok();
        // Windows lets only some users make links; without one the folder is just not there, which
        // lists the same way.
        #[cfg(windows)]
        let linked = std::os::windows::fs::symlink_dir(&drive, &link).is_ok();
        let logs = if linked { link } else { drive.clone() };

        let mut watcher = LogWatcher::new(logs, DateTime::UNIX_EPOCH);
        assert!(watcher.poll(u64::MAX, true).is_empty());
        assert!(watcher.caught_up());

        std::fs::create_dir(&drive).unwrap();
        let log = drive.join("output_log_2025-01-09_00-00-00.txt");
        append(&log, &joined(1, "a"));
        assert_eq!(watcher.poll(u64::MAX, true).len(), 1);

        // The drive goes away while its log is followed, and comes back.
        let away = dir.path().join("away");
        std::fs::rename(&drive, &away).unwrap();
        assert!(watcher.poll(u64::MAX, true).is_empty());
        std::fs::rename(&away, &drive).unwrap();
        append(&log, &joined(2, "b"));
        let entries = watcher.poll(u64::MAX, true);
        assert!(matches!(&entries.last().unwrap().entry, Some(Entry::PlayerJoined(p)) if p.display_name == "b"));
    }
}
