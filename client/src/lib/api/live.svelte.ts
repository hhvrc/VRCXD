import { create, fromBinary, toBinary } from '@bufbuild/protobuf';
import {
	ClientMessageSchema,
	ServerMessageSchema,
	type ClientMessage,
	type ServerEvent,
	type ServerHello,
	type ServerMessage
} from '#lib/gen/vrcx_live_pb.js';
import { mediaCookie, stopSharingGets } from '#lib/api/client.js';
import { startKeepalive, type Keepalive } from '#lib/api/keepalive.js';
import { debounce } from '#lib/helpers/debounce.js';

// One websocket (/1/ws, binary protobuf frames) for the whole UI, shared by every page that
// wants live state. The stream is live-only: pages seed their state from REST and apply the
// ServerEvents here on top. Reconnects with backoff. Browsers can't set headers on an upgrade, so
// the socket is let in by the server's HttpOnly cookie (mediaCookie), not the token in its URL,
// which a proxy would log. Events sent while the socket was down are gone, so
// every reconnect is announced (onReconnect, live.reconnects) for the stores to read again.
// Topics (topics.svelte.ts, docs/live-topics.md) ride the same socket: they subscribe after each
// ServerHello (onHello) and read their snapshots and deltas through onTopicMessage.

export type LiveState = {
	/** The server has said hello on the socket that is open now. */
	connected: boolean;
	error: string;
	serverVersion: string;
	/**
	 * When the server process started, on this page's clock (ms), or 0 before the first hello: the
	 * status bar's uptime is the server's, not the page's.
	 */
	serverStartedAt: number;
	/** Bumped each time the socket is back after being lost, or after a first try that failed: whatever came meanwhile was missed. */
	reconnects: number;
};

export const live = $state<LiveState>({
	connected: false,
	error: '',
	serverVersion: '',
	serverStartedAt: 0,
	reconnects: 0
});

type Listener = (event: ServerEvent) => void;
const listeners = new Set<Listener>();

/** Called for every ServerEvent while subscribed; returns the unsubscribe function. */
export function onLiveEvent(listener: Listener): () => void {
	listeners.add(listener);
	return () => listeners.delete(listener);
}

const reconnectListeners = new Set<() => void>();

/**
 * Called each time the socket is back after having been open before (a dropped connection, the
 * server restarting, a dead socket found by the heartbeat, or the last page closing it), or after
 * the first tries to open it failed, since the events in between were never seen. Not called for a
 * connection that works the first time. It waits for the server's hello: a server that accepts a
 * socket and dies before that has not answered, and is not asked for everything again on each try.
 * Runs before the hello's own listeners. Returns the unsubscribe.
 */
export function onReconnect(listener: () => void): () => void {
	reconnectListeners.add(listener);
	return () => reconnectListeners.delete(listener);
}

const lostListeners = new Set<() => void>();

/** Called when the open socket is gone, before any retry: what it carried is no longer current. Returns the unsubscribe. */
export function onLost(listener: () => void): () => void {
	lostListeners.add(listener);
	return () => lostListeners.delete(listener);
}

const helloListeners = new Set<(hello: ServerHello) => void>();

/**
 * Called for every ServerHello, the first and each one after a reconnect: the moment a topic
 * subscribes (again), since the server forgets subscriptions with the connection. Returns the unsubscribe.
 */
export function onHello(listener: (hello: ServerHello) => void): () => void {
	helloListeners.add(listener);
	return () => helloListeners.delete(listener);
}

/** A topic's snapshot, delta or closing. */
export type TopicMessage = Extract<ServerMessage['message'], { case: 'topicSnapshot' | 'topicDelta' | 'topicClosed' }>;
const topicListeners = new Set<(message: TopicMessage) => void>();

/** Called for every topic message on the socket; returns the unsubscribe. */
export function onTopicMessage(listener: (message: TopicMessage) => void): () => void {
	topicListeners.add(listener);
	return () => topicListeners.delete(listener);
}

/** The socket has said hello and the server answered: Subscribe now reaches a server that knows the topics. */
let helloSeen = false;

/** Whether the current connection has had its ServerHello. */
export const liveReady = () => helloSeen;

/** Sends on the socket when it is open and greeted; false when it is not (the next hello is the time to try again). */
export function sendLive(message: ClientMessage['message']): boolean {
	if (!socket || !helloSeen) return false;
	try {
		socket.send(toBinary(ClientMessageSchema, create(ClientMessageSchema, { message })));
		return true;
	} catch {
		return false;
	}
}

let socket: WebSocket | undefined;
let wanted = 0;
let retryDelay = 1000;
let retryTimer: ReturnType<typeof setTimeout> | undefined;
/** The page has been without a socket it wanted, so the next hello is a reconnect. */
let missed = false;
let keepalive: Keepalive | undefined;

function apply(event: ServerEvent) {
	for (const listener of listeners) listener(event);
}

let messageCount = 0;

/** Messages received on the live socket so far: the status bar's per-minute rate, as the original's wsState.messageCount. */
export const liveMessageCount = () => messageCount;

let opening = false;

function open() {
	if (socket || opening || wanted <= 0) return;
	if (mediaCookie.isReady()) return connect();
	opening = true;
	void mediaCookie.ensure().then(() => {
		opening = false;
		connect();
	});
}

function connect() {
	if (socket || wanted <= 0) return;
	const url = new URL('/1/ws', location.href);
	url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:';
	const ws = new WebSocket(url);
	let opened = false;
	ws.binaryType = 'arraybuffer';
	socket = ws;

	ws.onopen = () => {
		opened = true;
		const hello = create(ClientMessageSchema, {
			message: {
				case: 'hello',
				value: { clientId: '', clientName: 'vrcx-web', muteEvents: false, protocolVersion: 1 }
			}
		});
		ws.send(toBinary(ClientMessageSchema, hello));
		keepalive?.stop();
		keepalive = startKeepalive(
			() => ws.send(PING),
			() => drop(ws)
		);
	};
	ws.onmessage = (message: MessageEvent<ArrayBuffer>) => {
		// A socket closed here can still deliver what was on its way, older than the new socket's.
		if (socket !== ws) return;
		messageCount += 1;
		// Something changed on the server: a read asked for from here on must not join one sent before.
		stopSharingGets();
		keepalive?.received();
		const decoded = fromBinary(ServerMessageSchema, new Uint8Array(message.data));
		switch (decoded.message.case) {
			case 'hello': {
				const hello = decoded.message.value;
				live.serverVersion = hello.serverVersion;
				// Sent as a duration, so the server's clock need not agree with this one.
				live.serverStartedAt = Date.now() - Number(hello.uptimeMs);
				helloSeen = true;
				live.connected = true;
				live.error = '';
				// Only now: a server that takes sockets and drops them at once is still down.
				retryDelay = 1000;
				if (missed) {
					missed = false;
					live.reconnects += 1;
					for (const listener of reconnectListeners) listener();
				}
				for (const listener of helloListeners) listener(hello);
				break;
			}
			case 'event':
				apply(decoded.message.value);
				break;
			case 'topicSnapshot':
			case 'topicDelta':
			case 'topicClosed': {
				const message = decoded.message;
				for (const listener of topicListeners) listener(message);
				break;
			}
		}
	};
	ws.onerror = () => {
		if (socket !== ws) return;
		live.error = 'Live connection failed';
	};
	ws.onclose = (event) => {
		if (socket !== ws) return;
		if (event.code === 1008 || event.code === 4401) live.error = 'The server rejected the token';
		// Refused before it opened: the cookie may be gone (cleared, or set for an older token), so ask again.
		if (!opened) mediaCookie.forget();
		lost();
	};
}

const PING = toBinary(ClientMessageSchema, create(ClientMessageSchema, { message: { case: 'ping', value: {} } }));

/** The socket is gone: stop its heartbeat and, while a page still wants it, try again after the backoff. */
function lost() {
	socket = undefined;
	helloSeen = false;
	keepalive?.stop();
	keepalive = undefined;
	live.connected = false;
	missed = true;
	for (const listener of lostListeners) listener();
	if (wanted <= 0) return;
	clearTimeout(retryTimer);
	retryTimer = setTimeout(open, retryDelay);
	retryDelay = Math.min(retryDelay * 2, 30000);
}

/**
 * The heartbeat found the socket silent: give it up now rather than waiting for the browser's close
 * handshake, which on a dead connection can take minutes.
 */
function drop(ws: WebSocket) {
	if (socket !== ws) return;
	ws.onopen = ws.onmessage = ws.onerror = ws.onclose = null;
	try {
		ws.close(4000, 'no answer');
	} catch {
		// Already closing.
	}
	lost();
}

function online() {
	if (!wanted || socket) return;
	clearTimeout(retryTimer);
	retryTimer = undefined;
	open();
}

function close() {
	if (typeof window !== 'undefined') window.removeEventListener('online', online);
	if (retryTimer) clearTimeout(retryTimer);
	retryTimer = undefined;
	keepalive?.stop();
	keepalive = undefined;
	const ws = socket;
	socket = undefined;
	if (helloSeen) missed = true;
	helloSeen = false;
	ws?.close(1000, 'bye');
	live.connected = false;
}

// Call from a page's $effect and return the result as its cleanup: the socket opens for the
// first page that wants it and closes a few seconds after the last one goes away, so moving
// between pages (cleanup runs before the next page's effect) doesn't reconnect.
const CLOSE_GRACE_MS = 5000;
let closeTimer: ReturnType<typeof setTimeout> | undefined;

export function connectLive(): () => void {
	wanted += 1;
	if (wanted === 1 && typeof window !== 'undefined') window.addEventListener('online', online);
	if (closeTimer) {
		clearTimeout(closeTimer);
		closeTimer = undefined;
	}
	open();
	return () => {
		wanted -= 1;
		if (wanted <= 0) {
			wanted = 0;
			closeTimer = setTimeout(() => {
				closeTimer = undefined;
				if (wanted <= 0) close();
			}, CLOSE_GRACE_MS);
		}
	};
}

/**
 * Reloads a page's item when the server says it changed, from any path: the pipeline, a sync, a
 * refresh on another page, or the scheduled refreshes; and once after a reconnect, since a change in
 * between was missed. At most once every 30 seconds, because a reload can itself fetch from VRChat
 * and move live counts again.
 */
export function onItemChanged(kind: 'user' | 'world' | 'group' | 'avatar', id: () => string | undefined, reload: () => unknown): () => void {
	// The page has just loaded the item, so the first reload waits out the interval from now too.
	// A held reload is for the item that changed: the page may show another one by the time it is due.
	let changed: string | undefined;
	const reloadChanged = () => changed === id() && reload();
	const run = debounce(reloadChanged, { wait: 1000, maxWait: 30_000, minInterval: 30_000, lastRun: Date.now() });
	const unsubscribe = onLiveEvent((event) => {
		const target = id();
		if (!target) return;
		const matches =
			kind === 'user'
				? event.event.case === 'user' && event.event.value.userId === target
				: event.event.case === 'content' && event.event.value.kind === kind && event.event.value.id === target;
		if (!matches) return;
		changed = target;
		run();
	});
	const unsubscribeReconnect = onReconnect(() => {
		changed = id();
		if (changed) run();
	});
	return () => {
		run.cancel();
		unsubscribe();
		unsubscribeReconnect();
	};
}

export type LiveEventKind = NonNullable<ServerEvent['event']['case']>;

/**
 * The usual page wiring: keeps the socket open and calls `run`, debounced by `delay` ms (and at
 * least every `maxWait` ms while matching events keep coming), for each event that `matches` (a
 * list of event kinds, or a test), and once after a reconnect, since the events in between were
 * missed. Returns the cleanup, so an $effect can return it as it is.
 */
export function watchLive(matches: readonly LiveEventKind[] | ((event: ServerEvent) => boolean), run: () => unknown, delay: number, maxWait?: number): () => void {
	const test = typeof matches === 'function' ? matches : (event: ServerEvent) => !!event.event.case && matches.includes(event.event.case);
	const disconnect = connectLive();
	const refresh = debounce(run, { wait: delay, maxWait });
	const unsubscribe = onLiveEvent((event) => {
		if (test(event)) refresh();
	});
	const unsubscribeReconnect = onReconnect(refresh);
	return () => {
		refresh.cancel();
		unsubscribe();
		unsubscribeReconnect();
		disconnect();
	};
}
