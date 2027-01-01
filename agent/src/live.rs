//! The agent's connection to the server (`/1/ws`, `vrcx_live.proto`), as the Qt app's `log_service`
//! ran it: hello, the game state, then wait for `GameLogResume` (how far this PC's log is already
//! stored), then ship parsed log lines as `GameLogBatch` frames one at a time, each waiting for its
//! `GameLogAck`. `ClientAction`s are carried out on the PC. A dropped connection keeps the batch it
//! had not had acknowledged and sends it again; the server dedupes.

use std::collections::VecDeque;
use std::time::Duration;

use futures_util::{SinkExt, StreamExt};
use prost::Message as _;
use tokio::sync::{broadcast, mpsc, watch};
use tokio::time::{Instant, sleep_until};
use tokio_tungstenite::tungstenite::Message;
use tokio_tungstenite::tungstenite::client::IntoClientRequest;
use tracing::{debug, info, warn};

use crate::actions;
use crate::config::{self, Config};
use crate::game::{self, GameStatus, LaunchReport};
use crate::log_watcher::LogWatcher;
use crate::proto::log_entry::Entry;
use crate::proto::{
    ActionResult, ClientHello, ClientMessage, GameLogBatch, GameLogResume, GameState, IpcPacket, LogEntry, Ping,
    ProtocolVersion, ServerMessage, client_message, ipc_packet, server_message,
};
use crate::status::Status;

/// The batch size the original's `LogWatcher.Get` handed over.
const BATCH_SIZE: usize = 1000;
const RECONNECT_DELAY: Duration = Duration::from_secs(10);
/// A ping every 30 s; nothing at all from the server for 90 s means the connection is dead (the
/// server lost power, the router forgot it, the PC changed network) and it is opened again.
const PING_INTERVAL: Duration = Duration::from_secs(30);
const SILENCE_TIMEOUT: Duration = Duration::from_secs(90);
/// How often the logs are read once caught up: often while VRChat runs, rarely otherwise (it may
/// still be writing its last lines).
const POLL_WHILE_PLAYING: Duration = Duration::from_secs(1);
const POLL_IDLE: Duration = Duration::from_secs(10);
const BYTES_PER_POLL: u64 = 1 << 20;
/// Unsent batches before reading pauses: the log files are the buffer while the server is away.
const MAX_QUEUED_BATCHES: usize = 2;
/// How long after a second of the log began its entries are sent: the second itself, in which
/// VRChat may still write lines stamped with it, and half a second for a line to reach the file.
const SECOND_COMPLETE_AFTER: chrono::Duration = chrono::Duration::milliseconds(1500);

pub type Socket = tokio_tungstenite::WebSocketStream<tokio_tungstenite::MaybeTlsStream<tokio::net::TcpStream>>;

/// The server's http(s) base as its websocket address.
pub fn socket_url(server_address: &str) -> Result<url::Url, String> {
    let mut url = url::Url::parse(server_address.trim()).map_err(|e| format!("{server_address}: {e}"))?;
    let scheme = match url.scheme() {
        "https" | "wss" => "wss",
        "http" | "ws" => "ws",
        other => return Err(format!("{server_address}: {other} is not http or https")),
    };
    url.set_scheme(scheme).map_err(|()| format!("{server_address}: cannot use {scheme}"))?;
    let path = format!("{}/1/ws", url.path().trim_end_matches('/'));
    url.set_path(&path);
    Ok(url)
}

async fn connect(config: &Config) -> Result<Socket, String> {
    let url = socket_url(&config.server_address)?;
    let mut request = url.as_str().into_client_request().map_err(|e| e.to_string())?;
    request
        .headers_mut()
        .insert("VrcxToken", config.bearer_token.parse().map_err(|_| "the token is not a valid header")?);
    let (socket, _) = tokio::time::timeout(Duration::from_secs(15), tokio_tungstenite::connect_async(request))
        .await
        .map_err(|_| "timed out".to_owned())?
        .map_err(|e| e.to_string())?;
    Ok(socket)
}

/// Inputs the agent's tasks feed the connection.
pub struct Channels {
    pub relay: mpsc::Receiver<ipc_packet::Packet>,
    pub ipc_out: broadcast::Sender<Vec<u8>>,
    pub game: watch::Receiver<GameStatus>,
    /// The version the server's hello names, for `update::run`.
    pub server_version: watch::Sender<String>,
}

/// What a connection keeps across reconnects.
struct Shipper {
    config: Config,
    watcher: Option<LogWatcher>,
    pending: VecDeque<Vec<LogEntry>>,
    /// The entries of the newest second read, kept out of the batches while more lines of that
    /// second may follow: the poll stopped at its byte budget, or the second is not over yet.
    held: Vec<LogEntry>,
    status: Status,
    /// Whether the newest quit or join line read says VRChat quit on its own (the original's
    /// VrcClosedGracefully: set by the quit line, cleared by a join).
    closed_gracefully: bool,
    /// Whether the logs of the clients running said desktop mode, as last passed on.
    no_vr: Option<bool>,
    /// For the quit fix (`game::quit`), whose action runs apart from this.
    client_live: std::sync::Arc<std::sync::atomic::AtomicBool>,
}

/// `launch` is what the game watcher read of the game's process (`game::launch_report`).
fn game_state(game: GameStatus, closed_gracefully: bool, launch: LaunchReport) -> client_message::Message {
    client_message::Message::GameState(GameState {
        running: game.running,
        steamvr_running: game.steamvr_running,
        closed_gracefully: (!game.running && game.ran).then_some(closed_gracefully),
        hmd_afk: game.hmd_afk,
        // Of the running game only: the one that ran last says nothing about the next.
        no_vr: game.running && launch.no_vr,
        launch_arguments: launch.arguments,
    })
}

/// Runs for as long as the agent does.
pub async fn run(mut channels: Channels) {
    let mut shipper = Shipper::new(Config::load());
    loop {
        let config = Config::load();
        if config != shipper.config {
            info!("settings changed, starting over");
            shipper = Shipper::new(config);
        }
        if !shipper.config.is_configured() {
            shipper.status.set_state("not configured: run `vrcxd-agent setup --server <address> --token <token>`");
            tokio::time::sleep(PING_INTERVAL).await;
            continue;
        }
        if shipper.config.log_dir().is_none() {
            shipper
                .status
                .set_state("VRChat's log folder was not found; set it with `vrcxd-agent setup --log-dir <folder>`");
            tokio::time::sleep(PING_INTERVAL).await;
            continue;
        }
        shipper.status.set_state("connecting");
        match connect(&shipper.config).await {
            Ok(socket) => {
                info!("connected to {}", shipper.config.server_address);
                shipper.status.set_state("connected");
                let reason = shipper.session(socket, &mut channels).await;
                connection_lost();
                warn!("connection closed: {reason}; reconnecting in {}s", RECONNECT_DELAY.as_secs());
                shipper.status.set_state(&format!("disconnected: {reason}"));
            }
            Err(e) => {
                warn!("could not connect to {}: {e}", shipper.config.server_address);
                shipper.status.set_state(&format!("could not connect: {e}"));
            }
        }
        tokio::time::sleep(RECONNECT_DELAY).await;
    }
}

/// Takes back what the server had this PC show: nobody would tell the agent when it stops being so.
pub(crate) fn connection_lost() {
    actions::notify::stop_alarm();
    crate::tray::set_dot(false);
    crate::discord::clear();
    crate::voice::connection(None);
}

fn encode(message: client_message::Message) -> Message {
    Message::Binary(ClientMessage { message: Some(message) }.encode_to_vec().into())
}

fn timestamp_now() -> prost_types::Timestamp {
    let now = chrono::Utc::now();
    prost_types::Timestamp { seconds: now.timestamp(), nanos: now.timestamp_subsec_nanos() as i32 }
}

impl Shipper {
    fn new(config: Config) -> Self {
        Self {
            config,
            watcher: None,
            pending: VecDeque::new(),
            held: Vec::new(),
            status: Status::default(),
            closed_gracefully: false,
            no_vr: None,
            client_live: std::sync::Arc::default(),
        }
    }

    /// One connection, until it drops; why it ended.
    async fn session(&mut self, socket: Socket, channels: &mut Channels) -> String {
        // A restarted agent can be connected before the game watcher's first look. Taking the game
        // for stopped until then had a quiet log of a running VRChat told closed, and the server
        // did not know the instance again before the next one was entered.
        let game = match channels.game.wait_for(|game| game.looked).await {
            Ok(game) => *game,
            Err(_) => return "the game monitor stopped".into(),
        };
        let (mut tx, mut rx) = socket.split();
        let (results_tx, mut results_rx) = mpsc::channel::<ActionResult>(32);
        let config_stamp = config_modified();
        // Sends one message; a send that fails ends the session with the error as its reason.
        macro_rules! send {
            ($message:expr) => {
                if let Err(e) = tx.send(encode($message)).await {
                    return e.to_string();
                }
            };
        }

        let ctx = actions::Context {
            config: self.config.clone(),
            results: results_tx,
            ipc_out: channels.ipc_out.clone(),
            client_live: self.client_live.clone(),
        };
        let hello = ClientHello {
            protocol_version: ProtocolVersion::ProtocolVersion1 as u32,
            client_id: self.config.client_id.clone(),
            client_name: format!("vrcxd-agent/{}", env!("CARGO_PKG_VERSION")),
            // The agent only ships logs and runs actions; the server's live events are for pages.
            mute_events: true,
            capabilities: actions::capabilities().into_iter().map(|c| c as i32).collect(),
            os: std::env::consts::OS.to_owned(),
            folders: Some(actions::folders::report(&self.config)),
            preferred_game_account: self.config.preferred_game_account.trim().to_owned(),
            secondary_game_toasts: self.config.secondary_game_toasts,
            utc_offset_minutes: chrono::Local::now().offset().local_minus_utc() / 60,
        };
        let state = game_state(game, self.closed_gracefully, game::launch_report());
        for message in [client_message::Message::Hello(hello), state] {
            send!(message);
        }

        #[cfg(windows)]
        let mut listening = crate::ipc::LISTENING.subscribe();
        #[cfg(windows)]
        {
            let ready = *listening.borrow_and_update();
            send!(client_message::Message::IpcListening(ready));
        }
        let mut awaiting_ack = false;
        let mut resumed = false;
        let mut silence = Instant::now() + SILENCE_TIMEOUT;
        let mut ping = tokio::time::interval_at(Instant::now() + PING_INTERVAL, PING_INTERVAL);
        let mut next_poll = Instant::now();

        loop {
            let can_poll = resumed && self.watcher.is_some() && self.pending.len() < MAX_QUEUED_BATCHES;
            tokio::select! {
                ready = async {
                    #[cfg(windows)]
                    {
                        let _ = listening.changed().await;
                        *listening.borrow_and_update()
                    }
                    #[cfg(not(windows))]
                    std::future::pending::<bool>().await
                } => {
                    self.status.write();
                    send!(client_message::Message::IpcListening(ready));
                }
                frame = rx.next() => {
                    let bytes = match frame {
                        Some(Ok(Message::Binary(bytes))) => bytes,
                        Some(Ok(Message::Close(close))) => return close.map_or_else(|| "closed".into(), |c| format!("closed: {}", c.reason)),
                        Some(Ok(_)) => { silence = Instant::now() + SILENCE_TIMEOUT; continue }
                        Some(Err(e)) => return e.to_string(),
                        None => return "closed".into(),
                    };
                    // Any frame shows the connection is alive.
                    silence = Instant::now() + SILENCE_TIMEOUT;
                    let Ok(message) = ServerMessage::decode(bytes) else {
                        warn!("undecodable frame from the server, ignoring");
                        continue;
                    };
                    match message.message {
                        Some(server_message::Message::Hello(hello)) => {
                            info!("server {} speaks protocol {}", hello.server_version, hello.protocol_version);
                            channels.server_version.send_replace(hello.server_version);
                        }
                        Some(server_message::Message::GameLogResume(resume)) => {
                            self.resume(resume);
                            crate::voice::connection(Some(&self.config));
                            resumed = true;
                            next_poll = Instant::now();
                        }
                        Some(server_message::Message::GameLogAck(ack)) => {
                            debug!("batch acknowledged, {} accepted", ack.accepted);
                            if let Some(batch) = self.pending.pop_front() {
                                self.status.sent(batch.len());
                            }
                            awaiting_ack = false;
                        }
                        Some(server_message::Message::Action(action)) => {
                            actions::perform(action, &ctx);
                        }
                        // The agent subscribes to no topics (yet), so the topic messages never come.
                        Some(
                            server_message::Message::Pong(_)
                            | server_message::Message::Event(_)
                            | server_message::Message::TopicSnapshot(_)
                            | server_message::Message::TopicDelta(_)
                            | server_message::Message::TopicClosed(_),
                        )
                        | None => {}
                    }
                }
                _ = ping.tick() => {
                    if config_modified() != config_stamp && Config::load() != self.config {
                        return "the settings changed".into();
                    }
                    send!(client_message::Message::Ping(Ping {}));
                }
                () = sleep_until(silence) => {
                    return format!("no answer from the server for {}s", SILENCE_TIMEOUT.as_secs());
                }
                () = sleep_until(next_poll), if can_poll => {
                    let playing = channels.game.borrow().running;
                    let caught_up = self.poll(playing);
                    let wait = if !caught_up { Duration::ZERO } else if playing { POLL_WHILE_PLAYING } else { POLL_IDLE };
                    // What is held goes out as soon as its second is over, not a whole poll later.
                    next_poll = Instant::now() + self.held_for(chrono::Utc::now()).map_or(wait, |held| held.min(wait));
                }
                changed = channels.game.changed() => {
                    if changed.is_err() { return "the game monitor stopped".into() }
                    let game = *channels.game.borrow_and_update();
                    info!("VRChat running: {}, SteamVR running: {}", game.running, game.steamvr_running);
                    // Read the session's last lines first, so whether it quit on its own is known.
                    if !game.running {
                        self.poll(false);
                    }
                    next_poll = Instant::now();
                    let state = game_state(game, self.closed_gracefully, game::launch_report());
                    send!(state);
                }
                Some(packet) = channels.relay.recv() => {
                    let ipc = IpcPacket { received_at: Some(timestamp_now()), packet: Some(packet) };
                    send!(client_message::Message::Ipc(ipc));
                }
                Some(result) = results_rx.recv() => {
                    send!(client_message::Message::ActionResult(result));
                }
            }

            if resumed
                && !awaiting_ack
                && let Some(batch) = self.pending.front()
            {
                send!(client_message::Message::GameLog(GameLogBatch { entries: batch.clone() }));
                awaiting_ack = true;
            }
        }
    }

    fn resume(&mut self, resume: GameLogResume) {
        if let Some(watcher) = &self.watcher {
            if watcher.concurrent() == resume.concurrent_logs {
                return;
            }
            // Another version of the server, which takes the logs the other way: read again from
            // where it has them, what was not acknowledged included.
            self.watcher = None;
            self.pending.clear();
            self.held.clear();
        }
        // Lines at or before this are stored already; unset means send everything.
        let till = resume
            .last_entry_at
            .and_then(|t| chrono::DateTime::from_timestamp(t.seconds, t.nanos.max(0) as u32))
            .unwrap_or(chrono::DateTime::UNIX_EPOCH);
        let Some(dir) = self.config.log_dir() else { return };
        info!("watching {} for lines after {till}", dir.display());
        let (rules, problems) = crate::custom_logs::Rules::read(&self.config.custom_logs);
        for problem in problems {
            warn!("customLogs: {problem}");
        }
        let watcher = LogWatcher::new(dir, till).with_custom_logs(rules);
        self.watcher =
            Some(if resume.concurrent_logs { watcher.with_concurrent_logs(resume.open_logs) } else { watcher });
    }

    /// Reads new lines into batches; whether everything was read. `game_running` is whether any
    /// VRChat runs on this PC.
    fn poll(&mut self, game_running: bool) -> bool {
        let disabled = crate::settings::Settings::current().game_log_disabled;
        self.poll_at(BYTES_PER_POLL, game_running, chrono::Utc::now(), disabled)
    }

    /// `disabled` is the original's gameLogDisabled: the lines are read to keep the watcher at the
    /// end of the log, so none is sent later when it is turned off again, but none is shipped or
    /// acted on besides those that say which accounts play (`says_who_plays`): it is one account's
    /// choice, and the server must hear when another one plays. How VRChat closed is still noted, as
    /// the original's LogWatcher does: a log turned off while playing would make every way of
    /// quitting look like a crash.
    fn poll_at(
        &mut self,
        max_bytes: u64,
        game_running: bool,
        now: chrono::DateTime<chrono::Utc>,
        disabled: bool,
    ) -> bool {
        let Some(watcher) = self.watcher.as_mut() else { return true };
        let mut read = watcher.poll(max_bytes, game_running);
        let caught_up = watcher.caught_up();
        let concurrent = watcher.concurrent();
        let live = watcher.any_client_live();
        let no_vr = watcher.game_no_vr();
        self.client_live.store(live, std::sync::atomic::Ordering::Relaxed);
        for entry in &read {
            match entry.entry {
                Some(Entry::VrcQuit(_)) => self.closed_gracefully = true,
                Some(Entry::Location(_)) => self.closed_gracefully = false,
                _ => {}
            }
        }
        // One client quit, but the one that ran on until no game did has not: it crashed.
        if concurrent && !game_running && live {
            self.closed_gracefully = false;
        }
        let read_any = !read.is_empty();
        if disabled {
            self.held.retain(says_who_plays);
            read.retain(says_who_plays);
        } else if concurrent {
            if no_vr != self.no_vr {
                self.no_vr = no_vr;
                if let Some(no_vr) = no_vr {
                    crate::vr::set_game_no_vr(no_vr);
                }
            }
        } else {
            for entry in &read {
                match entry.entry {
                    Some(Entry::DesktopMode(_)) => crate::vr::set_game_no_vr(true),
                    Some(Entry::OpenvrInit(_)) => crate::vr::set_game_no_vr(false),
                    _ => {}
                }
            }
        }
        // The server answers a restarted agent with the time of the newest entry it stored, and
        // the agent then skips every line up to and including that second. So a second is sent
        // only when all of it has been read: not while the poll stopped short of the file's end
        // (though a poll that read nothing new has nothing to wait for), and not while the clock
        // says VRChat may still be writing lines stamped with it.
        let more_coming = !caught_up && read_any;
        let mut entries = std::mem::take(&mut self.held);
        entries.extend(read);
        if concurrent {
            // A line of one client says nothing about how far another one's log was written, so
            // every second waits until it is over, and takes its place before the later ones held.
            entries.sort_by_key(|e| e.created_at.map(|t| t.seconds));
            let going_on = |e: &LogEntry| second_completes_in(std::slice::from_ref(e), now).is_some();
            self.held = entries.split_off(entries.iter().position(going_on).unwrap_or(entries.len()));
        }
        if self.held.is_empty() && (more_coming || second_completes_in(&entries, now).is_some()) {
            self.held = entries.split_off(last_second_start(&entries));
        }
        self.pending.extend(batches(entries, BATCH_SIZE));
        caught_up
    }

    /// How long until what is held may be sent, when it is the clock it waits for.
    fn held_for(&self, now: chrono::DateTime<chrono::Utc>) -> Option<Duration> {
        // The first of them is the first to be ready.
        second_completes_in(self.held.get(..1)?, now)
    }
}

/// Whether a line says who signed in to a client, or that the client ended, and nothing of the game.
fn says_who_plays(entry: &LogEntry) -> bool {
    matches!(entry.entry, Some(Entry::UserAuthenticated(_) | Entry::VrcQuit(_) | Entry::LogClosed(_)))
}

/// How long until the second of the last entry is over and its lines surely written; `None` once
/// it is.
fn second_completes_in(entries: &[LogEntry], now: chrono::DateTime<chrono::Utc>) -> Option<Duration> {
    let second = entries.last()?.created_at?.seconds;
    let complete = chrono::DateTime::from_timestamp(second, 0)? + SECOND_COMPLETE_AFTER;
    (complete - now).to_std().ok().filter(|left| !left.is_zero())
}

/// Where the run of entries sharing the last entry's time starts.
fn last_second_start(entries: &[LogEntry]) -> usize {
    let last = entries.last().map(|e| e.created_at);
    entries.iter().rposition(|e| Some(e.created_at) != last).map_or(0, |i| i + 1)
}

/// Cuts the entries into batches of `size`, each running on past that until the time changes: a
/// batch that ended inside a second and was the last one stored lost the rest of that second after
/// a restart, as said in `poll_at`.
fn batches(mut entries: Vec<LogEntry>, size: usize) -> Vec<Vec<LogEntry>> {
    let mut out = Vec::new();
    while !entries.is_empty() {
        let mut end = entries.len().min(size.max(1));
        while end < entries.len() && entries[end].created_at == entries[end - 1].created_at {
            end += 1;
        }
        let rest = entries.split_off(end);
        out.push(std::mem::replace(&mut entries, rest));
    }
    out
}

fn config_modified() -> Option<std::time::SystemTime> {
    std::fs::metadata(config::path()).and_then(|m| m.modified()).ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn whether_vrchat_quit_on_its_own_is_said_only_once_it_stopped() {
        let state = |running, ran, graceful| match game_state(
            GameStatus { running, steamvr_running: true, ran, ..GameStatus::default() },
            graceful,
            LaunchReport::default(),
        ) {
            client_message::Message::GameState(s) => s,
            _ => unreachable!(),
        };
        assert_eq!(state(true, true, false).closed_gracefully, None);
        assert_eq!(state(false, false, true).closed_gracefully, None);
        assert_eq!(state(false, true, true).closed_gracefully, Some(true));
        assert_eq!(state(false, true, false).closed_gracefully, Some(false));
        assert!(state(false, true, false).steamvr_running);
    }

    #[test]
    fn the_state_says_what_the_game_was_started_with() {
        let state = |running, no_vr| match game_state(
            GameStatus { running, ran: true, ..GameStatus::default() },
            false,
            LaunchReport { arguments: "--fps=90 --no-vr".into(), no_vr },
        ) {
            client_message::Message::GameState(s) => s,
            _ => unreachable!(),
        };
        // The original's AppendDesktopMode: a running game started with --no-vr is in desktop mode.
        assert!(state(true, true).no_vr);
        assert!(!state(true, false).no_vr);
        assert!(!state(false, true).no_vr);
        // Its GetVRChatLaunchArguments: still told after the game closed.
        assert_eq!(state(true, true).launch_arguments, "--fps=90 --no-vr");
        assert_eq!(state(false, false).launch_arguments, "--fps=90 --no-vr");
    }

    fn entry_at(seconds: i64) -> LogEntry {
        LogEntry { created_at: Some(prost_types::Timestamp { seconds, nanos: 0 }), ..Default::default() }
    }

    fn seconds(batch: &[LogEntry]) -> Vec<i64> {
        batch.iter().map(|e| e.created_at.unwrap().seconds).collect()
    }

    #[test]
    fn a_batch_never_ends_inside_a_second() {
        let entries: Vec<LogEntry> = [1, 2, 2, 2, 3, 4, 4, 5].into_iter().map(entry_at).collect();
        let cut: Vec<Vec<i64>> = batches(entries, 3).iter().map(|b| seconds(b)).collect();
        // The first batch runs over its three entries to take the whole of second 2, and the
        // second one to take the whole of second 4.
        assert_eq!(cut, vec![vec![1, 2, 2, 2], vec![3, 4, 4], vec![5]]);
        assert!(batches(Vec::new(), 3).is_empty());
        // One second longer than a batch stays whole.
        assert_eq!(batches(vec![entry_at(7); 10], 3).len(), 1);
    }

    #[test]
    fn a_poll_cut_short_holds_its_last_second_for_the_next() {
        use std::io::Write;
        let dir = tempfile::tempdir().unwrap();
        let line = |second: u32| format!("2021.06.23 12:02:{second:02} Log        -  [Behaviour] OnPlayerJoined Bob\n");
        let text = [line(1), line(2), line(2), line(2), line(3)].concat();
        std::fs::File::create(dir.path().join("output_log_2021-06-23_12-00-00.txt"))
            .unwrap()
            .write_all(text.as_bytes())
            .unwrap();

        let mut shipper = Shipper::new(Config::default());
        shipper.watcher = Some(LogWatcher::new(dir.path().into(), chrono::DateTime::UNIX_EPOCH));
        // The byte budget ends the read after the second of the three lines of second 2.
        let now = chrono::Utc::now();
        assert!(!shipper.poll_at(line(1).len() as u64 * 3, true, now, false));
        assert_eq!(shipper.pending.len(), 1, "second 1 is complete and goes out");
        assert_eq!(shipper.held.len(), 2);

        assert!(shipper.poll_at(BYTES_PER_POLL, true, now, false));
        assert!(shipper.held.is_empty());
        let sent: Vec<usize> = shipper.pending.iter().map(Vec::len).collect();
        assert_eq!(sent, vec![1, 4], "the three lines of second 2 travel together");
    }

    // The original's "Disable GameLog": nothing is read for the server, and what was logged while it
    // was off is not sent when it is turned off again.
    #[test]
    fn upstream_1586_a_disabled_game_log_is_read_past_and_not_replayed_later() {
        use std::io::Write;
        let dir = tempfile::tempdir().unwrap();
        let line = |second: u32, name: &str| {
            format!("2021.06.23 12:02:{second:02} Log        -  [Behaviour] OnPlayerJoined {name}\n")
        };
        let mut log = std::fs::File::create(dir.path().join("output_log_2021-06-23_12-00-00.txt")).unwrap();
        log.write_all([line(1, "a"), line(2, "b")].concat().as_bytes()).unwrap();

        let mut shipper = Shipper::new(Config::default());
        shipper.watcher = Some(LogWatcher::new(dir.path().into(), chrono::DateTime::UNIX_EPOCH));
        let later = chrono::Utc::now() + chrono::Duration::hours(1);
        assert!(shipper.poll_at(BYTES_PER_POLL, true, later, true));
        assert!(shipper.pending.is_empty() && shipper.held.is_empty(), "nothing is shipped while it is off");

        // Turned on again: only what is logged from now on is sent.
        log.write_all(line(3, "c").as_bytes()).unwrap();
        assert!(shipper.poll_at(BYTES_PER_POLL, true, later, false));
        let sent: Vec<usize> = shipper.pending.iter().map(Vec::len).collect();
        assert_eq!(sent, vec![1]);
    }

    // The account that turned its log off signs out and another one signs in: with nothing sent, the
    // PC stayed the first one's and the second one's log stayed off with it.
    #[test]
    fn upstream_1989_a_disabled_game_log_still_says_which_account_plays() {
        const SIGN_IN: &str = "User Authenticated: Second (usr_c1644b5b-3ca4-45b4-97c6-a2a0de70d469)";
        const QUIT: &str = "VRCApplication: HandleApplicationQuit at 60.5";
        let dir = tempfile::tempdir().unwrap();
        let text: String = [SIGN_IN, "[Behaviour] OnPlayerJoined Bob", QUIT]
            .iter()
            .map(|l| format!("2021.06.23 12:02:01 Log        -  {l}\n"))
            .collect();
        std::fs::write(dir.path().join("output_log_2021-06-23_12-00-00.txt"), text).unwrap();
        let mut shipper = Shipper::new(Config::default());
        shipper.watcher =
            Some(LogWatcher::new(dir.path().into(), chrono::DateTime::UNIX_EPOCH).with_concurrent_logs([]));

        shipper.poll_at(BYTES_PER_POLL, true, chrono::Utc::now(), true);

        let sent: Vec<&Entry> = shipper.pending.iter().flatten().filter_map(|e| e.entry.as_ref()).collect();
        assert!(matches!(sent[..], [Entry::UserAuthenticated(_), Entry::VrcQuit(_)]), "{sent:?}");
    }

    // On Linux quitting VRChat was taken for a crash and it was started again, and killing it was not.
    #[test]
    fn upstream_1707_only_a_game_that_logged_no_quit_has_crashed() {
        const JOIN: &str =
            "[Behaviour] Entering Room: Home\n2021.06.23 12:02:02 Log        -  [Behaviour] Joining wrld_x:1";
        const QUIT: &str = "VRCApplication: HandleApplicationQuit at 60.5";
        let mut shipper = Shipper::new(Config::default());
        let mut session = |lines: &[&str], disabled: bool| {
            let dir = tempfile::tempdir().unwrap();
            shipper.watcher = Some(LogWatcher::new(dir.path().into(), chrono::DateTime::UNIX_EPOCH));
            let text: String = lines.iter().map(|l| format!("2021.06.23 12:02:01 Log        -  {l}\n")).collect();
            std::fs::write(dir.path().join("output_log_2021-06-23_12-00-00.txt"), text).unwrap();
            // The look at the log that comes before the server is told VRChat stopped.
            shipper.poll_at(BYTES_PER_POLL, false, chrono::Utc::now(), disabled);
            shipper.closed_gracefully
        };
        assert!(session(&[JOIN, QUIT], false), "quit from its menu or window");
        assert!(!session(&[JOIN], false), "killed");
        // The game log turned off while playing: quitting is still not a crash.
        assert!(session(&[JOIN, QUIT], true));
    }

    #[test]
    fn the_second_being_written_is_held_until_it_is_over() {
        use chrono::TimeZone;
        use std::io::Write;
        let dir = tempfile::tempdir().unwrap();
        let mut log = std::fs::File::create(dir.path().join("output_log_2021-06-23_12-00-00.txt")).unwrap();
        let line = |second: u32, name: &str| {
            format!("2021.06.23 12:02:{second:02} Log        -  [Behaviour] OnPlayerJoined {name}\n")
        };
        // The instant the log's 12:02:02 begins, whatever this PC's time zone is.
        let second_2 = chrono::Local.with_ymd_and_hms(2021, 6, 23, 12, 2, 2).unwrap().with_timezone(&chrono::Utc);
        let at = |millis: i64| second_2 + chrono::Duration::milliseconds(millis);
        let sent = |shipper: &Shipper| shipper.pending.iter().map(|b| seconds(b).len()).collect::<Vec<_>>();

        let mut shipper = Shipper::new(Config::default());
        shipper.watcher = Some(LogWatcher::new(dir.path().into(), chrono::DateTime::UNIX_EPOCH));
        log.write_all([line(1, "a"), line(2, "b")].concat().as_bytes()).unwrap();
        // Half a second into 12:02:02: second 1 is over, second 2 may get more lines.
        assert!(shipper.poll_at(BYTES_PER_POLL, true, at(500), false));
        assert_eq!(sent(&shipper), vec![1]);
        assert_eq!(shipper.held.len(), 1);
        assert_eq!(shipper.held_for(at(500)), Some(Duration::from_millis(1000)));

        // VRChat writes another line stamped 12:02:02 after that poll: it joins the held one, and
        // the two go out together once the second is over, so the server never stores half of it.
        log.write_all(line(2, "c").as_bytes()).unwrap();
        assert!(shipper.poll_at(BYTES_PER_POLL, true, at(900), false));
        assert_eq!(sent(&shipper), vec![1]);
        assert!(shipper.poll_at(BYTES_PER_POLL, true, at(1500), false));
        assert_eq!(sent(&shipper), vec![1, 2]);
        assert!(shipper.held.is_empty());
        assert_eq!(shipper.held_for(at(1500)), None);

        // A later line does not let the newest second out early, but everything before it goes.
        log.write_all([line(3, "d"), line(3, "e"), line(4, "f")].concat().as_bytes()).unwrap();
        assert!(shipper.poll_at(BYTES_PER_POLL, true, at(2100), false));
        assert_eq!(sent(&shipper), vec![1, 2, 2]);
        assert_eq!(seconds(&shipper.held).len(), 1);
    }

    #[test]
    fn upstream_1989_with_two_clients_a_second_waits_until_it_is_over_in_both_logs() {
        use chrono::TimeZone;
        use std::io::Write;
        let dir = tempfile::tempdir().unwrap();
        let log =
            |n: u32| std::fs::File::create(dir.path().join(format!("output_log_2021-06-23_12-00-0{n}.txt"))).unwrap();
        let line = |second: u32| format!("2021.06.23 12:02:{second:02} Log        -  [Behaviour] OnPlayerJoined Bob\n");
        let second_2 = chrono::Local.with_ymd_and_hms(2021, 6, 23, 12, 2, 2).unwrap().with_timezone(&chrono::Utc);
        let at = |millis: i64| second_2 + chrono::Duration::milliseconds(millis);
        let (mut first, mut second) = (log(1), log(2));
        let mut shipper = Shipper::new(Config::default());
        shipper.watcher =
            Some(LogWatcher::new(dir.path().into(), chrono::DateTime::UNIX_EPOCH).with_concurrent_logs([]));

        first.write_all([line(2), line(3)].concat().as_bytes()).unwrap();
        shipper.poll_at(BYTES_PER_POLL, true, at(1100), false);
        assert!(shipper.pending.is_empty(), "the other log may still get a line of second 2");
        second.write_all(line(2).as_bytes()).unwrap();
        shipper.poll_at(BYTES_PER_POLL, true, at(1600), false);
        shipper.poll_at(BYTES_PER_POLL, true, at(2600), false);
        let sent: Vec<i64> = shipper.pending.iter().flat_map(|b| seconds(b)).collect();
        let base = second_2.timestamp();
        assert_eq!(sent.iter().filter(|s| **s == base).count(), 2);
        assert!(sent.is_sorted());
    }

    // One client quit from its menu, then the other crashed: that is still a crash.
    #[test]
    fn upstream_1989_the_last_client_decides_whether_the_game_quit_on_its_own() {
        use std::io::Write;
        let dir = tempfile::tempdir().unwrap();
        let log =
            |n: u32| std::fs::File::create(dir.path().join(format!("output_log_2021-06-23_12-00-0{n}.txt"))).unwrap();
        const QUIT: &str = "2021.06.23 12:03:00 Log        -  VRCApplication: HandleApplicationQuit at 60.5\n";
        const JOIN: &str = "2021.06.23 12:02:00 Log        -  [Behaviour] OnPlayerJoined Bob\n";
        let (mut first, mut second) = (log(1), log(2));
        first.write_all(JOIN.as_bytes()).unwrap();
        second.write_all(JOIN.as_bytes()).unwrap();
        let mut shipper = Shipper::new(Config::default());
        shipper.watcher =
            Some(LogWatcher::new(dir.path().into(), chrono::DateTime::UNIX_EPOCH).with_concurrent_logs([]));
        let live = |shipper: &Shipper| shipper.client_live.load(std::sync::atomic::Ordering::Relaxed);

        first.write_all(QUIT.as_bytes()).unwrap();
        shipper.poll_at(BYTES_PER_POLL, true, chrono::Utc::now(), false);
        assert!(live(&shipper), "the quit fix must leave the other client alone");
        shipper.poll_at(BYTES_PER_POLL, false, chrono::Utc::now(), false);
        assert!(!shipper.closed_gracefully);

        second.write_all(QUIT.as_bytes()).unwrap();
        shipper.poll_at(BYTES_PER_POLL, false, chrono::Utc::now(), false);
        assert!(shipper.closed_gracefully && !live(&shipper));
    }

    #[test]
    fn upstream_1989_a_server_that_takes_logs_the_other_way_starts_the_reading_over() {
        let dir = tempfile::tempdir().unwrap();
        let mut shipper =
            Shipper::new(Config { vrchat_log_dir: dir.path().display().to_string(), ..Default::default() });
        let concurrent = |shipper: &Shipper| shipper.watcher.as_ref().map(LogWatcher::concurrent);
        shipper.resume(GameLogResume::default());
        assert_eq!(concurrent(&shipper), Some(false));
        shipper.pending.push_back(vec![entry_at(1)]);
        shipper.resume(GameLogResume::default());
        assert_eq!(shipper.pending.len(), 1, "a reconnect sends it again");
        shipper.resume(GameLogResume { concurrent_logs: true, ..Default::default() });
        assert_eq!(concurrent(&shipper), Some(true));
        assert!(shipper.pending.is_empty(), "read again from the file");
    }

    #[test]
    fn the_socket_is_under_the_server_address() {
        assert_eq!(socket_url("http://server:5280").unwrap().as_str(), "ws://server:5280/1/ws");
        assert_eq!(socket_url("https://vrcx.example/base/").unwrap().as_str(), "wss://vrcx.example/base/1/ws");
        assert!(socket_url("ftp://server").is_err());
        assert!(socket_url("not a url").is_err());
    }

    /// One session against a local websocket: what it sends (the hello, the game state, a relayed
    /// IPC packet, a batch after the server's resume) and the server's close as its reason.
    #[tokio::test]
    async fn a_session_sends_its_messages_and_ends_with_the_servers_close() {
        use tokio_tungstenite::tungstenite::protocol::CloseFrame;
        use tokio_tungstenite::tungstenite::protocol::frame::coding::CloseCode;

        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = format!("ws://{}", listener.local_addr().unwrap());
        let server = tokio::spawn(async move {
            let (stream, _) = listener.accept().await.unwrap();
            let mut ws = tokio_tungstenite::accept_async(stream).await.unwrap();
            async fn next(
                ws: &mut tokio_tungstenite::WebSocketStream<tokio::net::TcpStream>,
            ) -> client_message::Message {
                match ws.next().await {
                    Some(Ok(Message::Binary(bytes))) => ClientMessage::decode(bytes).unwrap().message.unwrap(),
                    other => panic!("expected a message, got {other:?}"),
                }
            }
            let hello = next(&mut ws).await;
            let state = next(&mut ws).await;
            #[cfg(windows)]
            assert!(matches!(next(&mut ws).await, client_message::Message::IpcListening(_)));
            let ipc = next(&mut ws).await;
            let reply = ServerMessage {
                message: Some(server_message::Message::GameLogResume(crate::proto::GameLogResume::default())),
            };
            ws.send(Message::Binary(reply.encode_to_vec().into())).await.unwrap();
            let batch = next(&mut ws).await;
            let close = CloseFrame { code: CloseCode::Normal, reason: "bye".into() };
            ws.send(Message::Close(Some(close))).await.unwrap();
            (hello, state, ipc, batch)
        });

        let (socket, _) = tokio_tungstenite::connect_async(url).await.unwrap();
        let (relay_tx, relay) = mpsc::channel(4);
        let (ipc_out, _) = broadcast::channel(4);
        let (_game_tx, game) = watch::channel(GameStatus { looked: true, ..GameStatus::default() });
        let (server_version, _) = watch::channel(String::new());
        let mut channels = Channels { relay, ipc_out, game, server_version };
        let mut shipper = Shipper::new(Config::default());
        shipper.pending.push_back(vec![entry_at(1)]);
        relay_tx.send(ipc_packet::Packet::Noty(crate::proto::LogText { text: "hi".into() })).await.unwrap();

        let reason = shipper.session(socket, &mut channels).await;

        assert_eq!(reason, "closed: bye");
        let (hello, state, ipc, batch) = server.await.unwrap();
        assert!(matches!(hello, client_message::Message::Hello(h) if h.mute_events));
        assert!(matches!(state, client_message::Message::GameState(_)));
        assert!(matches!(ipc, client_message::Message::Ipc(p) if p.packet.is_some()));
        assert!(matches!(batch, client_message::Message::GameLog(b) if b.entries.len() == 1));
    }

    /// A restarted agent whose server has a log open that was quiet for a while. The game watcher's
    /// first look, `looked`, comes only after the connection. Returns the first game state sent, and
    /// what is said of the logs within a second of the resume.
    async fn after_a_restart(looked: GameStatus) -> (GameState, Vec<Entry>) {
        const LOG: &str = "output_log_2021-06-23_12-00-01.txt";
        let dir = tempfile::tempdir().unwrap();
        // Held open, as by the VRChat that writes it.
        let mut log = std::fs::File::create(dir.path().join(LOG)).unwrap();
        std::io::Write::write_all(
            &mut log,
            b"2021.06.23 12:02:01 Log        -  [Behaviour] Joining wrld_a:1~region(eu)\n",
        )
        .unwrap();
        log.set_modified(std::time::SystemTime::now() - Duration::from_secs(60)).unwrap();

        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = format!("ws://{}", listener.local_addr().unwrap());
        let server = tokio::spawn(async move {
            let (stream, _) = listener.accept().await.unwrap();
            let mut ws = tokio_tungstenite::accept_async(stream).await.unwrap();
            let (mut state, mut told) = (None, Vec::new());
            // Resumed only once the first state came, then listened to for a second.
            let mut until = Instant::now() + Duration::from_secs(30);
            while let Ok(Some(Ok(frame))) = tokio::time::timeout_at(until, ws.next()).await {
                let Message::Binary(bytes) = frame else { continue };
                match ClientMessage::decode(bytes).unwrap().message {
                    Some(client_message::Message::GameState(first)) if state.is_none() => {
                        state = Some(first);
                        // Everything in the log is stored already.
                        let resume = GameLogResume {
                            concurrent_logs: true,
                            open_logs: vec![LOG.into()],
                            last_entry_at: Some(prost_types::Timestamp {
                                seconds: chrono::Utc::now().timestamp() - 30,
                                nanos: 0,
                            }),
                            ..Default::default()
                        };
                        let resume = ServerMessage { message: Some(server_message::Message::GameLogResume(resume)) };
                        ws.send(Message::Binary(resume.encode_to_vec().into())).await.unwrap();
                        until = Instant::now() + Duration::from_secs(1);
                    }
                    Some(client_message::Message::GameLog(batch)) => {
                        told.extend(batch.entries.into_iter().filter_map(|e| e.entry));
                    }
                    _ => {}
                }
            }
            // The socket too, so that it is still open when this is read.
            (state.expect("a game state"), told, ws)
        });

        let (socket, _) = tokio_tungstenite::connect_async(url).await.unwrap();
        let (_relay_tx, relay) = mpsc::channel(4);
        let (ipc_out, _) = broadcast::channel(4);
        let (game_tx, game) = watch::channel(GameStatus::default());
        let (server_version, _) = watch::channel(String::new());
        let mut channels = Channels { relay, ipc_out, game, server_version };
        let mut shipper =
            Shipper::new(Config { vrchat_log_dir: dir.path().display().to_string(), ..Default::default() });
        let first_look = async {
            tokio::time::sleep(Duration::from_millis(300)).await;
            game_tx.send_replace(looked);
            let (state, told, _open) = server.await.unwrap();
            (state, told)
        };
        tokio::select! {
            answer = first_look => answer,
            reason = shipper.session(socket, &mut channels) => panic!("the session ended: {reason}"),
        }
    }

    // Voice control had no context (409) after the agent restarted during a game, until the next
    // instance was entered.
    #[tokio::test]
    async fn a_restarted_agent_does_not_close_the_log_of_the_vrchat_that_ran_on() {
        let running = GameStatus { looked: true, running: true, ran: true, ..GameStatus::default() };
        let (state, told) = after_a_restart(running).await;
        assert!(state.running, "the first state is what the first look found");
        // Elsewhere whether the log is held is asked of Wine's processes, which a test has none of.
        if cfg!(windows) {
            assert!(told.is_empty(), "{told:?}");
        }
    }

    #[tokio::test]
    async fn a_restarted_agent_closes_the_log_of_a_vrchat_that_ended_meanwhile() {
        let (state, told) = after_a_restart(GameStatus { looked: true, ..GameStatus::default() }).await;
        assert!(!state.running);
        assert!(matches!(told[..], [Entry::LogClosed(_)]), "{told:?}");
    }
}
