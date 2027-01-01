//! Tails VRChat's `output_log_*.txt` files and parses their new complete lines. A port of the Qt
//! app's `log_watcher.cpp`: oldest file first, complete lines only (a partial one is read again once
//! VRChat finishes it), a file shorter than what was read starts over, and files last written before
//! the server's resume point are skipped.
//!
//! Every VRChat client writes a log of its own (upstream #1989). The original reads all of them into
//! one state, so with two clients running, the account and instance flip between the two. Here the
//! server keeps the state of each log apart, by its file name, and the watcher follows all of them
//! at once. It hands their entries over in the order of their times, whichever file they are in: the
//! server's resume point is one time for the whole PC, so nothing older may come after what was
//! sent. A log whose VRChat is gone without a quit line gets a `log_closed` entry, since the game
//! may still run on in another client.
//!
//! A server older than that keeps one account and one instance per PC. For it, one file is followed
//! at a time and the next is opened only when the followed one has ended.
//!
//! Sizes come from `std::fs::metadata`, which on Windows asks the open file rather than the folder
//! listing, so a log VRChat still holds open shows its real length.

use std::collections::{HashMap, HashSet, VecDeque};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::SystemTime;

use chrono::{DateTime, Duration, Utc};
use tracing::warn;

use crate::custom_logs::{CustomLogs, Rules};
use crate::log_parser::{LogContext, is_quit_line, parse_line};
use crate::proto::log_entry::Entry;
use crate::proto::{LogEntry, LogNoData};

/// A followed file is left only once nothing was written to it for this long: VRChat still writes
/// a few lines after the one that says it quits.
const SETTLED: Duration = Duration::seconds(2);
/// Where nothing better says whether a log's VRChat still runs (see `ended`), a log not written to
/// for this long is taken as finished. A running VRChat is rarely silent for that long, and if it
/// was, its later lines are still sent, after the log followed in its place.
const SILENT: Duration = Duration::minutes(5);
/// How much of one file is read before looking again at which of them is furthest behind.
const TURN_BYTES: u64 = 64 * 1024;

#[derive(Debug, Default)]
struct FileState {
    length: u64,
    position: u64,
    waiting_for_complete_line: bool,
    /// The file said VRChat quits, or was read to its end while no VRChat ran.
    ended: bool,
    ctx: LogContext,
    /// The rest is for following several files at once.
    /// The file's own last lines say VRChat quits.
    quit: bool,
    /// The server still considered this file open at resume, even if its quit predates the cursor.
    resumed: bool,
    /// Nothing writes the file any more, though it does not say VRChat quit.
    closed: bool,
    /// Seen fully read and still open while VRChat ran: the log of a running client.
    live: bool,
    /// Something of this file was handed over, so the server knows it.
    sent: bool,
    /// How the client started, once its log says so.
    no_vr: Option<bool>,
    /// The time of the first line, until lines are read.
    starts: Option<DateTime<Utc>>,
    /// Entries read, waiting for the other files to come as far.
    queue: VecDeque<LogEntry>,
}

impl FileState {
    /// How far into the log's time this file was read.
    fn progress(&self) -> DateTime<Utc> {
        self.ctx.last_line_time().or(self.starts).unwrap_or(DateTime::UNIX_EPOCH)
    }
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
    /// Follow every file at once: the server keeps their states apart.
    concurrent: bool,
    /// The logs the server has as those of running clients, until the first poll has seen them.
    open_logs: HashSet<String>,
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

/// The time of the file's first line that carries one, looked for in its first few kilobytes.
fn first_line_time(path: &Path) -> Option<DateTime<Utc>> {
    let mut head = Vec::new();
    File::open(path).ok()?.take(4096).read_to_end(&mut head).ok()?;
    String::from_utf8_lossy(&head).lines().find_map(|line| crate::log_parser::line_time(line, None))
}

fn entry_time(entry: &LogEntry) -> DateTime<Utc> {
    entry.created_at.and_then(|t| DateTime::from_timestamp(t.seconds, 0)).unwrap_or(DateTime::UNIX_EPOCH)
}

fn log_closed(file_name: &str, at: DateTime<Utc>) -> LogEntry {
    LogEntry {
        created_at: Some(prost_types::Timestamp { seconds: at.timestamp(), nanos: 0 }),
        file_name: file_name.to_owned(),
        entry: Some(Entry::LogClosed(LogNoData {})),
    }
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
            if is_quit_line(line) {
                state.ended = true;
                state.quit = true;
            }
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
        Self {
            dir,
            till,
            files: HashMap::new(),
            current: None,
            caught_up: false,
            custom_logs: Arc::default(),
            concurrent: false,
            open_logs: HashSet::new(),
        }
    }

    /// Follows every log at once, for a server that keeps them apart. `open_logs` are those it has
    /// as the logs of running clients: they are looked at however long ago they were written, and
    /// one that is not there any more is reported closed.
    pub fn with_concurrent_logs(self, open_logs: impl IntoIterator<Item = String>) -> Self {
        Self { concurrent: true, open_logs: open_logs.into_iter().collect(), ..self }
    }

    pub fn concurrent(&self) -> bool {
        self.concurrent
    }

    /// Whether a client that has not said it quits is known to run.
    pub fn any_client_live(&self) -> bool {
        self.files.values().any(|s| s.live && !s.quit)
    }

    /// Whether the PC's game runs in desktop mode: only when every running client does, since one in
    /// VR is what the headset's overlay is for. `None` while one of them has not said.
    pub fn game_no_vr(&self) -> Option<bool> {
        let mut live = self.files.values().filter(|s| s.live && !s.quit).peekable();
        live.peek()?;
        live.try_fold(true, |all, s| s.no_vr.map(|no_vr| all && no_vr))
    }

    /// Also sends the lines the user's own rules match.
    pub fn with_custom_logs(self, rules: Rules) -> Self {
        Self { custom_logs: Arc::new(rules), ..self }
    }

    /// Whether the last poll read everything it may read now. For a server that takes one log at a
    /// time that is the followed file to its end; other files may be waiting for that one to end.
    pub fn caught_up(&self) -> bool {
        self.caught_up
    }

    /// Reads what was appended since the last call: to every file, or, for a server that takes one
    /// log at a time, to the followed file and, when that has ended, to the oldest file that has
    /// something unread. `game_running` is whether any VRChat runs on this PC.
    pub fn poll(&mut self, max_bytes: u64, game_running: bool) -> Vec<LogEntry> {
        self.poll_at(max_bytes, game_running, Utc::now())
    }

    fn poll_at(&mut self, max_bytes: u64, game_running: bool, now: DateTime<Utc>) -> Vec<LogEntry> {
        if self.concurrent {
            return self.poll_all(max_bytes, game_running, now, &crate::platform::is_file_unlocked);
        }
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

    /// Reads all files, always the one furthest behind in time, and hands over the entries every
    /// file has been read past. `unlocked` is whether no VRChat has the file open any more.
    fn poll_all(
        &mut self,
        max_bytes: u64,
        game_running: bool,
        now: DateTime<Utc>,
        unlocked: &dyn Fn(&Path) -> bool,
    ) -> Vec<LogEntry> {
        let mut remaining = max_bytes;
        let mut files = list_log_files(&self.dir);
        // One deleted, truncated or replaced starts over.
        self.files.retain(|name, state| files.iter().any(|f| &f.name == name && f.length >= state.position));
        files.retain(|f| {
            f.modified >= self.till || self.files.contains_key(&f.name) || self.open_logs.contains(&f.name)
        });
        for file in &files {
            let custom_logs = &self.custom_logs;
            let state = self.files.entry(file.name.clone()).or_insert_with(|| FileState {
                resumed: self.open_logs.contains(&file.name),
                ctx: LogContext::with_custom_logs(CustomLogs::new(custom_logs.clone())),
                ..FileState::default()
            });
            if state.position == 0 && state.starts.is_none() {
                state.starts = first_line_time(&file.path);
            }
        }

        // A file that cannot be read now is tried again at the next poll and holds up no other.
        let mut unreadable = HashSet::new();
        let horizon = loop {
            // Of files as far behind, the one that became active first.
            let behind = files
                .iter()
                .filter(|f| !unreadable.contains(&f.name) && unread(&self.files, f))
                .min_by_key(|f| self.files[&f.name].progress());
            let Some(file) = behind else { break None };
            let Some(state) = self.files.get_mut(&file.name) else { break None };
            if remaining == 0 {
                break Some(state.progress());
            }
            state.length = file.length;
            let turn = remaining.min(TURN_BYTES);
            let (mut left, before) = (turn, state.position);
            let mut read = Vec::new();
            read_new_lines(file, state, self.till, &mut read, &mut left);
            remaining -= turn - left;
            if state.position == before && !state.waiting_for_complete_line {
                unreadable.insert(file.name.clone());
            }
            if state.position > before {
                state.closed = false;
            }
            for entry in &read {
                match entry.entry {
                    Some(Entry::VrcQuit(_)) => state.resumed = false,
                    Some(Entry::DesktopMode(_)) => state.no_vr = Some(true),
                    Some(Entry::OpenvrInit(_)) => state.no_vr = Some(false),
                    _ => {}
                }
            }
            state.queue.extend(read);
        };
        self.caught_up = horizon.is_none();

        for file in &files {
            if unread(&self.files, file) {
                continue;
            }
            let Some(state) = self.files.get_mut(&file.name) else { continue };
            if state.closed && game_running {
                // Closed when the last game ended; another one runs now.
                state.live = false;
            }
            // A newer log may have advanced the shared cursor beyond this quit. In that case
            // send only a close for the old, released file. Never replay the quit action.
            if (state.quit && !state.resumed) || state.closed {
                continue;
            }
            // What still reaches a file just written is waited for.
            if now - file.modified >= SETTLED && (!game_running || unlocked(&file.path)) {
                state.closed = true;
                if state.sent || !state.queue.is_empty() || state.resumed {
                    let last = state.ctx.last_line_time().unwrap_or(self.till);
                    // A client seen running was in its instance until now; an old log until its last line.
                    state.queue.push_back(log_closed(&file.name, if state.live { now } else { last }));
                }
                // While no game runs it stays known which client ended without quitting.
                state.live &= !game_running;
            } else if game_running {
                state.live = true;
            }
        }

        let mut entries = Vec::new();
        for name in self.open_logs.drain().filter(|name| !files.iter().any(|f| &f.name == name)) {
            entries.push(log_closed(&name, self.till));
        }
        loop {
            // In the files' order for the same second; within a file always in its own order.
            let next = files
                .iter()
                .filter_map(|f| Some((f, entry_time(self.files.get(&f.name)?.queue.front()?))))
                .min_by_key(|(_, at)| *at);
            let Some((file, at)) = next else { break };
            // The second the reading stopped in may go on in that file.
            if horizon.is_some_and(|horizon| at >= horizon) {
                break;
            }
            let Some(state) = self.files.get_mut(&file.name) else { break };
            state.sent = true;
            entries.extend(state.queue.pop_front());
        }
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

    /// Polls as if only the files in `open` were still held by a VRChat.
    fn poll_held(watcher: &mut LogWatcher, open: &[&Path], now: DateTime<Utc>, budget: u64) -> Vec<LogEntry> {
        watcher.poll_all(budget, !open.is_empty(), now, &|path| !open.contains(&path))
    }

    /// Each entry as its file's last digit and what it is: the player's name, `Q`uit or `X` (closed).
    fn told(entries: &[LogEntry]) -> Vec<String> {
        let what = |e: &LogEntry| match &e.entry {
            Some(Entry::PlayerJoined(p)) => p.display_name.clone(),
            Some(Entry::VrcQuit(_)) => "Q".into(),
            Some(Entry::LogClosed(_)) => "X".into(),
            other => format!("{other:?}"),
        };
        entries.iter().map(|e| format!("{}{}", sources(std::slice::from_ref(e)), what(e))).collect()
    }

    // With two VRChats running, the second one's log was sent only once the first one's had ended.
    #[test]
    fn upstream_1989_two_live_logs_are_followed_at_once_in_the_order_of_their_times() {
        let dir = tempfile::tempdir().unwrap();
        let paths = [1, 2].map(|n| dir.path().join(format!("output_log_2025-01-04_00-00-0{n}.txt")));
        let mut first = live(&paths[0]);
        let mut second = live(&paths[1]);
        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH).with_concurrent_logs([]);
        first.write_all([joined(1, "a"), joined(5, "d")].concat().as_bytes()).unwrap();
        second.write_all([joined(2, "b"), joined(3, "c")].concat().as_bytes()).unwrap();
        assert_eq!(told(&watcher.poll(u64::MAX, true)), ["1a", "2b", "2c", "1d"]);
        assert!(watcher.caught_up() && watcher.any_client_live());

        // One quits: that says nothing of the other, which goes on.
        first.write_all(QUIT.as_bytes()).unwrap();
        second.write_all(joined(7, "e").as_bytes()).unwrap();
        assert_eq!(told(&watcher.poll(u64::MAX, true)), ["2e", "1Q"]);
        assert!(watcher.any_client_live());
        second.write_all(QUIT.as_bytes()).unwrap();
        assert_eq!(told(&watcher.poll(u64::MAX, true)), ["2Q"]);
        assert!(!watcher.any_client_live());
    }

    #[test]
    fn a_quit_before_the_resume_cursor_closes_only_the_stale_log() {
        let dir = tempfile::tempdir().unwrap();
        let old = "output_log_2025-01-04_00-00-01.txt";
        let current = "output_log_2025-01-04_00-00-02.txt";
        append(&dir.path().join(old), &[joined(1, "a"), QUIT.into()].concat());
        let path = dir.path().join(current);
        append(&path, &joined(2, "b"));
        let now = Utc::now();
        let mut watcher = LogWatcher::new(dir.path().into(), now).with_concurrent_logs([old.into(), current.into()]);
        let later = now + Duration::minutes(1);
        assert!(poll_held(&mut watcher, &[&path], later, 0).is_empty());
        assert_eq!(told(&poll_held(&mut watcher, &[&path], later, u64::MAX)), ["1X"]);
        assert!(poll_held(&mut watcher, &[&path], later, u64::MAX).is_empty());
    }

    #[test]
    fn upstream_1989_a_client_that_crashes_is_told_closed_once_and_the_other_is_not() {
        let dir = tempfile::tempdir().unwrap();
        let paths = [1, 2].map(|n| dir.path().join(format!("output_log_2025-01-04_00-00-0{n}.txt")));
        append(&paths[0], &joined(1, "a"));
        append(&paths[1], &joined(2, "b"));
        let (one, two) = (paths[0].as_path(), paths[1].as_path());
        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH).with_concurrent_logs([]);
        // Silent for hours, as a client left in an idle world, but still held open: it runs.
        let later = Utc::now() + Duration::hours(5);
        assert_eq!(told(&poll_held(&mut watcher, &[one, two], later, u64::MAX)), ["1a", "2b"]);

        let closed = poll_held(&mut watcher, &[two], later, u64::MAX);
        assert_eq!(told(&closed), ["1X"]);
        assert_eq!(entry_time(&closed[0]).timestamp(), later.timestamp(), "it ran until now");
        assert!(watcher.any_client_live());
        assert!(poll_held(&mut watcher, &[two], later, u64::MAX).is_empty());

        // The other one crashes too, and no game runs: that is what a relaunch goes by.
        assert_eq!(told(&poll_held(&mut watcher, &[], later, u64::MAX)), ["2X"]);
        assert!(watcher.any_client_live(), "the last one ended without quitting");
    }

    #[test]
    fn upstream_1989_an_old_crash_is_closed_before_the_session_that_followed_it() {
        let dir = tempfile::tempdir().unwrap();
        let paths = [1, 2].map(|n| dir.path().join(format!("output_log_2025-01-04_00-00-0{n}.txt")));
        append(&paths[0], &joined(1, "a"));
        append(&paths[1], &joined(9, "b"));
        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH).with_concurrent_logs([]);
        let entries = poll_held(&mut watcher, &[&paths[1]], Utc::now() + Duration::hours(1), u64::MAX);
        assert_eq!(told(&entries), ["1a", "1X", "2b"]);
        assert_eq!(entries[0].created_at, entries[1].created_at, "at its last line");
    }

    // The resume point is one time for the PC: an entry older than one handed over would be lost to
    // an agent restarted between the two.
    #[test]
    fn upstream_1989_a_backlog_read_in_parts_never_goes_back_in_time() {
        let dir = tempfile::tempdir().unwrap();
        for n in [1, 2, 3] {
            let lines: String = (0..15).map(|i| joined(i * 3 + n, "p")).collect();
            append(&dir.path().join(format!("output_log_2025-01-04_00-00-0{n}.txt")), &lines);
        }
        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH).with_concurrent_logs([]);
        let mut all = Vec::new();
        for _ in 0..200 {
            all.extend(watcher.poll(joined(1, "p").len() as u64 * 2, true));
            if watcher.caught_up() {
                break;
            }
        }
        assert!(watcher.caught_up());
        assert_eq!(all.len(), 45);
        assert!(all.is_sorted_by_key(entry_time));
    }

    #[test]
    fn upstream_1989_logs_the_server_has_open_are_looked_at_however_old() {
        let dir = tempfile::tempdir().unwrap();
        let name = |n: u32| format!("output_log_2025-01-04_00-00-0{n}.txt");
        append(&dir.path().join(name(1)), &joined(1, "a"));
        append(&dir.path().join(name(2)), &joined(1, "b"));
        // Everything is stored already, and both files were last written before that. The third is gone.
        let till = Utc::now() + Duration::minutes(1);
        let watch =
            |open: &[u32]| LogWatcher::new(dir.path().into(), till).with_concurrent_logs(open.iter().map(|n| name(*n)));
        let later = till + Duration::hours(1);
        let held = dir.path().join(name(2));
        let mut watcher = watch(&[1, 2, 3]);
        assert_eq!(told(&poll_held(&mut watcher, &[&held], later, u64::MAX)), ["3X", "1X"]);
        assert!(watcher.any_client_live());
        // Not of interest to the server: nothing to say.
        assert!(poll_held(&mut watch(&[]), &[&held], later, u64::MAX).is_empty());
    }

    #[test]
    fn upstream_1989_the_pc_is_in_desktop_mode_only_when_every_client_is() {
        let dir = tempfile::tempdir().unwrap();
        let mode = |second: u32, what: &str| format!("2021.06.23 12:02:{second:02} Log        -  {what}\r\n");
        let mut first = live(&dir.path().join("output_log_2025-01-04_00-00-01.txt"));
        let mut second = live(&dir.path().join("output_log_2025-01-04_00-00-02.txt"));
        let mut watcher = LogWatcher::new(dir.path().into(), DateTime::UNIX_EPOCH).with_concurrent_logs([]);
        first.write_all(mode(1, "VR Disabled").as_bytes()).unwrap();
        second.write_all(joined(1, "a").as_bytes()).unwrap();
        watcher.poll(u64::MAX, true);
        assert_eq!(watcher.game_no_vr(), None, "the second has not said");
        second.write_all(mode(2, "Initializing VRSDK.").as_bytes()).unwrap();
        watcher.poll(u64::MAX, true);
        assert_eq!(watcher.game_no_vr(), Some(false));
        second.write_all(QUIT.as_bytes()).unwrap();
        watcher.poll(u64::MAX, true);
        assert_eq!(watcher.game_no_vr(), Some(true));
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
