import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { create, fromBinary, toBinary } from '@bufbuild/protobuf';
import { ClientMessageSchema, ServerMessageSchema, type ClientMessage } from '../gen/vrcx_live_pb.js';

const cookie = vi.hoisted(() => ({ ready: true, asked: 0, resolve: () => {}, getsStopped: 0 }));
vi.mock('#lib/api/client.js', () => ({
	mediaCookie: {
		isReady: () => cookie.ready,
		ensure: () => {
			cookie.asked += 1;
			return new Promise<void>((resolve) => (cookie.resolve = () => ((cookie.ready = true), resolve())));
		},
		forget: () => (cookie.ready = false)
	},
	stopSharingGets: () => (cookie.getsStopped += 1)
}));

// A stand-in for the browser's WebSocket: the test opens, feeds and drops it.
class FakeSocket {
	static all: FakeSocket[] = [];
	binaryType = '';
	sent: ClientMessage[] = [];
	closed = false;
	onopen: (() => void) | null = null;
	onmessage: ((message: { data: ArrayBuffer }) => void) | null = null;
	onerror: (() => void) | null = null;
	onclose: ((event: { code: number }) => void) | null = null;
	constructor(readonly url: URL) {
		FakeSocket.all.push(this);
	}
	send(data: Uint8Array) {
		this.sent.push(fromBinary(ClientMessageSchema, data));
	}
	close() {
		this.closed = true;
	}
	open() {
		this.onopen?.();
	}
	/** Opened, and the server has answered with its hello. */
	ready() {
		this.open();
		this.receive({ message: { case: 'hello', value: { serverVersion: 'test' } } });
	}
	receive(message: Parameters<typeof create<typeof ServerMessageSchema>>[1]) {
		const bytes = toBinary(ServerMessageSchema, create(ServerMessageSchema, message));
		this.onmessage?.({ data: bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) as ArrayBuffer });
	}
	drop(code = 1006) {
		this.onclose?.({ code });
	}
	pings() {
		return this.sent.filter((m) => m.message.case === 'ping').length;
	}
}

const latest = () => FakeSocket.all[FakeSocket.all.length - 1];
const presence = (userId: string) => ({ message: { case: 'event' as const, value: { event: { case: 'presence' as const, value: { userId, state: 'online' } } } } });

let live: typeof import('../api/live.svelte.js');
let disconnect: () => void;

beforeEach(async () => {
	vi.useFakeTimers();
	vi.resetModules();
	FakeSocket.all = [];
	cookie.ready = true;
	cookie.asked = 0;
	cookie.getsStopped = 0;
	vi.stubGlobal('window', new EventTarget());
	vi.stubGlobal('WebSocket', FakeSocket);
	vi.stubGlobal('location', { href: 'http://vrcx.test/feed' });
	live = await import('../api/live.svelte.js');
	disconnect = live.connectLive();
	latest().ready();
	cookie.getsStopped = 0;
});

afterEach(() => {
	disconnect();
	vi.advanceTimersByTime(10_000);
	vi.unstubAllGlobals();
	vi.useRealTimers();
});

test('returning online bypasses backoff and keeps a healthy connection', () => {
	latest().onclose?.({ code: 1006 });
	window.dispatchEvent(new Event('online'));
	expect(FakeSocket.all).toHaveLength(2);
	latest().ready();
	window.dispatchEvent(new Event('online'));
	vi.advanceTimersByTime(2000);
	expect(FakeSocket.all).toHaveLength(2);
});

describe('live socket hello', () => {
	test('the server uptime in the hello is when the server started, not when the page loaded', () => {
		vi.setSystemTime(new Date('2026-11-18T12:00:00Z'));
		latest().receive({ message: { case: 'hello', value: { serverVersion: '1.0', uptimeMs: 3_600_000n } } });
		expect(live.live.serverStartedAt).toBe(Date.parse('2026-11-18T11:00:00Z'));
	});
});

describe('live socket and shared reads', () => {
	// A read asked for after an event must not be handed the answer of one sent before it.
	test('every message from the server stops GETs under way from being shared', () => {
		latest().receive(presence('usr_a'));
		latest().receive(presence('usr_b'));
		expect(cookie.getsStopped).toBe(2);
	});
});

describe('live socket cookie', () => {
	test('a socket refused before it opened waits for the cookie to be set again, then connects', async () => {
		latest().drop();
		vi.advanceTimersByTime(60_000);
		expect(FakeSocket.all).toHaveLength(2);
		expect(cookie.asked).toBe(0);
		latest().drop(); // refused: it never opened
		const refused = FakeSocket.all.length;
		vi.advanceTimersByTime(60_000);
		expect(cookie.asked).toBe(1);
		expect(FakeSocket.all).toHaveLength(refused);

		cookie.resolve();
		await vi.advanceTimersByTimeAsync(0);
		expect(FakeSocket.all).toHaveLength(refused + 1);
	});
});

describe('live socket heartbeat', () => {
	test('says hello, then pings every 30 seconds as the agent does', () => {
		const ws = latest();
		expect(ws.sent[0].message.case).toBe('hello');
		// The cookie lets it in; a token in the URL would be in the proxy's logs.
		expect(ws.url.search).toBe('');
		vi.advanceTimersByTime(29_999);
		expect(ws.pings()).toBe(0);
		vi.advanceTimersByTime(1);
		expect(ws.pings()).toBe(1);
		ws.receive({ message: { case: 'pong', value: {} } });
		vi.advanceTimersByTime(30_000);
		expect(ws.pings()).toBe(2);
	});

	test('an answering server keeps the socket', () => {
		const ws = latest();
		for (let i = 0; i < 10; i++) {
			vi.advanceTimersByTime(30_000);
			ws.receive({ message: { case: 'pong', value: {} } });
		}
		expect(ws.closed).toBe(false);
		expect(FakeSocket.all).toHaveLength(1);
		expect(live.live.connected).toBe(true);
	});

	test('90 seconds of silence is a dead socket: it is given up and opened again', () => {
		const ws = latest();
		vi.advanceTimersByTime(89_999);
		expect(ws.closed).toBe(false);
		vi.advanceTimersByTime(1);
		expect(ws.closed).toBe(true);
		expect(live.live.connected).toBe(false);
		// The backoff, then a new socket.
		vi.advanceTimersByTime(1000);
		expect(FakeSocket.all).toHaveLength(2);
		expect(latest()).not.toBe(ws);
	});
});

describe('live socket reconnects', () => {
	test('the first connection is not a reconnect; each one after is, once', () => {
		const heard = vi.fn();
		live.onReconnect(heard);
		expect(heard).not.toHaveBeenCalled();
		expect(live.live.reconnects).toBe(0);
		latest().drop();
		vi.advanceTimersByTime(1000);
		latest().ready();
		expect(heard).toHaveBeenCalledTimes(1);
		expect(live.live.reconnects).toBe(1);
		latest().drop();
		vi.advanceTimersByTime(1000);
		latest().ready();
		expect(heard).toHaveBeenCalledTimes(2);
	});

	test('a first connection that needed a retry is a reconnect: the pages read what they show before it was up', async () => {
		vi.resetModules();
		const fresh = await import('../api/live.svelte.js');
		const heard = vi.fn();
		fresh.onReconnect(heard);
		const stop = fresh.connectLive();
		latest().drop();
		await vi.advanceTimersByTimeAsync(1000);
		cookie.resolve();
		await vi.advanceTimersByTimeAsync(0);
		latest().ready();
		expect(heard).toHaveBeenCalledTimes(1);
		stop();
	});

	test('a server that accepts sockets and drops them unanswered is not back: no reads, and the backoff grows', () => {
		const heard = vi.fn();
		live.onReconnect(heard);
		latest().drop();
		for (const delay of [1000, 2000, 4000]) {
			const before = FakeSocket.all.length;
			vi.advanceTimersByTime(delay - 1);
			expect(FakeSocket.all).toHaveLength(before);
			vi.advanceTimersByTime(1);
			expect(FakeSocket.all).toHaveLength(before + 1);
			latest().open();
			expect(live.live.connected).toBe(false);
			latest().drop();
		}
		expect(heard).not.toHaveBeenCalled();
		vi.advanceTimersByTime(8000);
		latest().ready();
		expect(heard).toHaveBeenCalledTimes(1);
		expect(live.live.connected).toBe(true);
		// Back for real: the next loss starts from a second again.
		latest().drop();
		const before = FakeSocket.all.length;
		vi.advanceTimersByTime(1000);
		expect(FakeSocket.all).toHaveLength(before + 1);
	});

	test('the reads after a reconnect do not join GETs sent while the socket was down', () => {
		let stopped = 0;
		live.onReconnect(() => (stopped = cookie.getsStopped));
		latest().drop();
		vi.advanceTimersByTime(1000);
		latest().ready();
		expect(stopped).toBe(1);
	});

	test('what a closed socket still delivers is ignored', () => {
		const heard = vi.fn();
		live.onLiveEvent(heard);
		const old = latest();
		disconnect();
		vi.advanceTimersByTime(5000);
		expect(old.closed).toBe(true);
		disconnect = live.connectLive();
		old.receive(presence('usr_old'));
		old.receive({ message: { case: 'hello', value: { serverVersion: 'old' } } });
		expect(heard).not.toHaveBeenCalled();
		expect([live.live.connected, live.liveReady()]).toEqual([false, false]);
		latest().ready();
		latest().receive(presence('usr_new'));
		expect(heard).toHaveBeenCalledTimes(1);
	});

	test('watchLive reads again once after a reconnect, as well as for its events', () => {
		const run = vi.fn();
		const stop = live.watchLive(['presence'], run, 750);
		latest().receive(presence('usr_a'));
		vi.advanceTimersByTime(750);
		expect(run).toHaveBeenCalledTimes(1);
		latest().drop();
		vi.advanceTimersByTime(1000);
		latest().ready();
		vi.advanceTimersByTime(750);
		expect(run).toHaveBeenCalledTimes(2);
		stop();
	});

	test('watchLive runs under a steady stream of events, at least every maxWait', () => {
		const run = vi.fn();
		const stop = live.watchLive(['presence'], run, 750, 3000);
		for (let i = 0; i < 20; i++) {
			latest().receive(presence('usr_a'));
			vi.advanceTimersByTime(500);
		}
		// Ten seconds of events half a second apart: a reset-on-every-event debounce never ran.
		expect(run).toHaveBeenCalledTimes(3);
		stop();
		vi.advanceTimersByTime(5000);
		expect(run).toHaveBeenCalledTimes(3);
	});
});

describe('onItemChanged', () => {
	const user = (userId: string) => ({ message: { case: 'event' as const, value: { event: { case: 'user' as const, value: { userId, changed: ['status'] } } } } });

	test('a reload held for one item is dropped when the page shows another by then', () => {
		let shown: string | undefined = 'usr_a';
		const reload = vi.fn();
		const stop = live.onItemChanged('user', () => shown, reload);
		latest().receive(user('usr_a'));
		shown = 'usr_b';
		vi.advanceTimersByTime(30_000);
		expect(reload).not.toHaveBeenCalled();
		// The item shown now still reloads when it changes itself, also while the other's was held.
		shown = 'usr_a';
		latest().receive(user('usr_a'));
		shown = 'usr_b';
		latest().receive(user('usr_b'));
		vi.advanceTimersByTime(30_000);
		expect(reload).toHaveBeenCalledTimes(1);
		stop();
	});

	test('a reconnect reloads the open item once, and nothing when none is open', () => {
		let shown: string | undefined;
		const reload = vi.fn();
		const stop = live.onItemChanged('user', () => shown, reload);
		const reconnect = () => {
			latest().drop();
			vi.advanceTimersByTime(1000);
			latest().ready();
			latest().receive({ message: { case: 'pong', value: {} } });
		};
		reconnect();
		vi.advanceTimersByTime(30_000);
		expect(reload).not.toHaveBeenCalled();
		shown = 'usr_a';
		reconnect();
		vi.advanceTimersByTime(30_000);
		expect(reload).toHaveBeenCalledTimes(1);
		stop();
		reconnect();
		vi.advanceTimersByTime(60_000);
		expect(reload).toHaveBeenCalledTimes(1);
	});
});
