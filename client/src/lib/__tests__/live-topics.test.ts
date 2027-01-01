import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { create, fromBinary, toBinary, type MessageInitShape } from '@bufbuild/protobuf';
import { timestampFromDate } from '@bufbuild/protobuf/wkt';
import { ClientMessageSchema, FriendEntrySchema, ServerMessageSchema, TopicCloseReason, type ClientMessage, type FriendEntry, type Subscribe } from '../gen/vrcx_live_pb.js';
import type { Friend } from '../api/types.js';

vi.mock('#lib/api/client.js', () => ({ mediaCookie: { isReady: () => true, ensure: async () => {}, forget: () => {} }, stopSharingGets: () => {} }));

// The browser's WebSocket, driven by the test (as in live-socket.test.ts).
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
	receive(message: Parameters<typeof create<typeof ServerMessageSchema>>[1]) {
		const bytes = toBinary(ServerMessageSchema, create(ServerMessageSchema, message));
		this.onmessage?.({ data: bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) as ArrayBuffer });
	}
	drop(code = 1006) {
		this.onclose?.({ code });
	}
	hello(topics = ['friends']) {
		this.receive({ message: { case: 'hello', value: { protocolVersion: 1, serverVersion: 'test', topics } } });
	}
	subscribes(): Subscribe[] {
		return this.sent.flatMap((m) => (m.message.case === 'subscribe' ? [m.message.value] : []));
	}
	unsubscribes(): number[] {
		return this.sent.flatMap((m) => (m.message.case === 'unsubscribe' ? [m.message.value.subId] : []));
	}
	lastSubId() {
		const all = this.subscribes();
		return all[all.length - 1].subId;
	}
	snapshot(subId: number, rev: bigint, friends: FriendEntry[]) {
		this.receive({ message: { case: 'topicSnapshot', value: { subId, rev, payload: { case: 'friends', value: { friends } } } } });
	}
	delta(subId: number, rev: bigint, upserts: FriendEntry[], removedUserIds: string[] = []) {
		this.receive({ message: { case: 'topicDelta', value: { subId, rev, payload: { case: 'friends', value: { upserts, removedUserIds } } } } });
	}
}

const latest = () => FakeSocket.all[FakeSocket.all.length - 1];
const entry = (userId: string, friendNumber: number, more: MessageInitShape<typeof FriendEntrySchema> = {}) =>
	create(FriendEntrySchema, { userId, friendNumber, displayName: userId, state: 'offline', status: 'active', trustLevel: 'Trusted User', ...more });
const ids = (friends: Friend[] | undefined) => friends?.map((f) => f.userId);

let live: typeof import('../api/live.svelte.js');
let topics: typeof import('../live/topics/friends.svelte.js');

beforeEach(async () => {
	vi.useFakeTimers();
	vi.resetModules();
	FakeSocket.all = [];
	vi.stubGlobal('WebSocket', FakeSocket);
	vi.stubGlobal('location', { href: 'http://vrcx.test/' });
	live = await import('../api/live.svelte.js');
	topics = await import('../live/topics/friends.svelte.js');
});

afterEach(() => {
	vi.advanceTimersByTime(10_000);
	vi.unstubAllGlobals();
	vi.useRealTimers();
});

describe('live topics', () => {
	test('Photon shares a lobby, patches history, resubscribes on gaps and clears on refusal or release', async () => {
		const { PhotonLobby } = await import('../live/topics/photon.svelte.js');
		const a = new PhotonLobby();
		const b = new PhotonLobby();
		const stop = a.watch('usr_me');
		const close = b.watch('usr_me');
		const ws = latest();
		ws.open();
		ws.hello(['photon']);
		expect(ws.subscribes()).toEqual([expect.objectContaining({ topic: 'photon', accountId: 'usr_me' })]);
		const subId = ws.lastSubId();
		ws.receive({ message: { case: 'topicSnapshot', value: { subId, rev: 1n, payload: { case: 'photon', value: {
			state: { enabled: true, players: [{ photonId: 2, join: { inVrMode: false } }] }, events: [{ text: 'old' }, { text: 'evicted' }]
		} } } } });
		expect(a.snapshot.players[0].join?.inVrMode).toBe(false);
		stop();
		expect(a.snapshot.enabled).toBe(false);
		const delta = (rev: bigint) => ws.receive({ message: { case: 'topicDelta', value: { subId, rev, payload: { case: 'photon', value: {
			events: { keep: 1, prepend: [{ text: 'new' }] }
		} } } } });
		delta(2n);
		expect(b.snapshot.events.map((e) => e.text)).toEqual(['new', 'old']);
		delta(4n);
		expect(ws.lastSubId()).not.toBe(subId);
		expect(b.status).toBe('connecting');
		expect(b.snapshot.events).toEqual([]);
		ws.drop();
		expect(b.snapshot.enabled).toBe(false);
		vi.advanceTimersByTime(1000);
		const next = latest();
		next.open();
		next.hello(['photon']);
		expect(b.status).toBe('connecting');
		next.receive({ message: { case: 'topicSnapshot', value: { subId: next.lastSubId(), rev: 1n, payload: { case: 'photon', value: {
			state: { enabled: true, master: 7 }, previousEvents: [{ text: 'previous' }]
		} } } } });
		expect(b.snapshot.master).toBe(7);
		expect(b.snapshot.events).toEqual([]);
		expect(b.snapshot.previousEvents[0].text).toBe('previous');
		next.receive({ message: { case: 'topicClosed', value: { subId: next.lastSubId(), reason: TopicCloseReason.UNKNOWN_TOPIC } } });
		expect(b.status).toBe('closed');
		expect(b.snapshot.enabled).toBe(false);
		close();
	});

	test('subscribes after the hello, takes the snapshot and applies deltas in order', () => {
		const handle = topics.friendsTopic('usr_me');
		const ws = latest();
		ws.open();
		expect(ws.subscribes()).toHaveLength(0);
		ws.hello();
		expect(ws.subscribes()).toEqual([expect.objectContaining({ topic: 'friends', accountId: 'usr_me' })]);
		expect(handle.status).toBe('connecting');

		const sub = ws.lastSubId();
		ws.snapshot(sub, 1n, [entry('usr_b', 2), entry('usr_a', 1)]);
		expect(handle.status).toBe('live');
		expect(ids(handle.value)).toEqual(['usr_b', 'usr_a']);

		ws.delta(sub, 2n, [entry('usr_a', 1, { state: 'online', location: 'wrld_x:1', locationSince: timestampFromDate(new Date('2026-11-18T12:00:00Z')) })]);
		expect(handle.value?.find((f) => f.userId === 'usr_a')).toMatchObject({ state: 'online', location: 'wrld_x:1', locationSince: '2026-11-18T12:00:00.000Z' });
		ws.delta(sub, 3n, [entry('usr_c', 3)], ['usr_b']);
		expect(ids(handle.value)).toEqual(['usr_a', 'usr_c']);
		handle.release();
	});

	test('onDelta hears each applied delta with the list before and after it, never a snapshot, a dropped delta or a released holder', () => {
		const handle = topics.friendsTopic('usr_me');
		const ws = latest();
		ws.open();
		ws.hello();
		const sub = ws.lastSubId();
		const heard: string[] = [];
		const stop = handle.onDelta((payload, before, after) => heard.push(`${payload.case}: ${ids(before)} -> ${ids(after)}`));
		ws.snapshot(sub, 1n, [entry('usr_a', 1)]);
		expect(heard).toEqual([]);
		ws.delta(sub, 2n, [entry('usr_b', 2)]);
		ws.delta(sub, 4n, [entry('usr_gap', 3)]);
		expect(heard).toEqual(['friends: usr_a -> usr_a,usr_b']);
		stop();
		const later = ws.lastSubId();
		ws.snapshot(later, 1n, [entry('usr_a', 1)]);
		ws.delta(later, 2n, [entry('usr_c', 3)]);
		expect(heard).toHaveLength(1);
		handle.release();
	});

	test('a delta whose rev is not the next one is dropped and the topic subscribed again', () => {
		const handle = topics.friendsTopic('usr_me');
		const ws = latest();
		ws.open();
		ws.hello();
		const first = ws.lastSubId();
		ws.snapshot(first, 1n, [entry('usr_a', 1)]);
		ws.delta(first, 3n, [entry('usr_gap', 2)]);
		// Not applied; a new subscription replaces the old one.
		expect(ids(handle.value)).toEqual(['usr_a']);
		expect(ws.unsubscribes()).toEqual([first]);
		const second = ws.lastSubId();
		expect(second).not.toBe(first);
		// The old stream's stragglers are ignored; the new snapshot replaces the copy.
		ws.delta(first, 4n, [entry('usr_old', 9)]);
		ws.snapshot(second, 1n, [entry('usr_a', 1), entry('usr_gap', 2)]);
		expect(ids(handle.value)).toEqual(['usr_a', 'usr_gap']);
		handle.release();
	});

	test('a reconnect subscribes again and the fresh snapshot replaces the copy', () => {
		const handle = topics.friendsTopic('usr_me');
		let ws = latest();
		ws.open();
		ws.hello();
		ws.snapshot(ws.lastSubId(), 1n, [entry('usr_a', 1), entry('usr_b', 2)]);
		expect(handle.status).toBe('live');
		ws.drop();
		// Not current from the moment the socket is gone, not only once it is back.
		expect(handle.status).toBe('connecting');
		vi.advanceTimersByTime(1000);
		ws = latest();
		ws.open();
		ws.hello();
		expect(ws.subscribes()).toHaveLength(1);
		// Kept while the new snapshot is on its way.
		expect(ids(handle.value)).toEqual(['usr_a', 'usr_b']);
		ws.snapshot(ws.lastSubId(), 1n, [entry('usr_b', 2)]);
		expect(ids(handle.value)).toEqual(['usr_b']);
		handle.release();
	});

	test('holders share one subscription; the last release unsubscribes', () => {
		const a = topics.friendsTopic('usr_me');
		const b = topics.friendsTopic('usr_me');
		const other = topics.friendsTopic('usr_alt');
		const ws = latest();
		ws.open();
		ws.hello();
		expect(ws.subscribes().map((s) => s.accountId)).toEqual(['usr_me', 'usr_alt']);
		const mine = ws.subscribes()[0].subId;
		ws.snapshot(mine, 1n, [entry('usr_a', 1)]);
		expect(ids(a.value)).toEqual(['usr_a']);
		expect(ids(b.value)).toEqual(['usr_a']);
		a.release();
		a.release();
		expect(ws.unsubscribes()).toEqual([]);
		b.release();
		expect(ws.unsubscribes()).toEqual([mine]);
		other.release();
		// Nothing holds the socket now: it closes after its grace period.
		vi.advanceTimersByTime(6000);
		expect(ws.closed).toBe(true);
	});

	test('repeated stream errors back off per topic until a snapshot arrives', () => {
		const handle = topics.friendsTopic('usr_me');
		const ws = latest();
		ws.open();
		ws.hello();
		const fail = () => ws.receive({ message: { case: 'topicClosed', value: { subId: ws.lastSubId(), reason: TopicCloseReason.ERROR } } });
		for (const wait of [1000, 2000, 4000, 8000, 16000, 30000, 30000]) {
			const id = ws.lastSubId();
			fail();
			vi.advanceTimersByTime(wait - 1);
			expect(ws.lastSubId()).toBe(id);
			vi.advanceTimersByTime(1);
			expect(ws.lastSubId()).not.toBe(id);
		}
		ws.snapshot(ws.lastSubId(), 1n, []);
		const id = ws.lastSubId();
		fail();
		vi.advanceTimersByTime(1000);
		expect(ws.lastSubId()).not.toBe(id);
		handle.release();
	});

	test('an overflow subscribes again after a wait; a refusal closes it for good', () => {
		const handle = topics.friendsTopic('usr_me');
		const ws = latest();
		ws.open();
		ws.hello();
		const first = ws.lastSubId();
		ws.snapshot(first, 1n, [entry('usr_a', 1)]);
		ws.receive({ message: { case: 'topicClosed', value: { subId: first, reason: TopicCloseReason.OVERFLOW } } });
		expect(ws.subscribes()).toHaveLength(1);
		vi.advanceTimersByTime(1000);
		expect(ws.subscribes()).toHaveLength(2);
		const second = ws.lastSubId();
		ws.receive({ message: { case: 'topicClosed', value: { subId: second, reason: TopicCloseReason.UNKNOWN_TOPIC } } });
		expect(handle.status).toBe('closed');
		vi.advanceTimersByTime(5000);
		expect(ws.subscribes()).toHaveLength(2);
		handle.release();
	});

	test('a row maps to the REST shape: what the server leaves empty is left out', () => {
		const handle = topics.friendsTopic('usr_me');
		const ws = latest();
		ws.open();
		ws.hello();
		ws.snapshot(ws.lastSubId(), 1n, [
			entry('usr_a', 1, { statusDescription: '', location: 'offline', platform: 'android', pendingOffline: true, tags: ['system_trust_known'], nameHue: 7 })
		]);
		expect(handle.value?.[0]).toEqual({
			friendNumber: 1,
			friendsSince: '',
			userId: 'usr_a',
			displayName: 'usr_a',
			trustLevel: 'Trusted User',
			state: 'offline',
			status: 'active',
			statusDescription: undefined,
			location: 'offline',
			travelingToLocation: undefined,
			locationSince: undefined,
			onlineFor: undefined,
			lastActivity: undefined,
			lastLogin: undefined,
			thumbnailImageUrl: undefined,
			tags: ['system_trust_known'],
			developerType: '',
			platform: 'android',
			nickname: undefined,
			pendingOffline: true,
			nameHue: 7,
			iconFrame: undefined,
			profileEffect: undefined
		});
		handle.release();
	});
});

describe('Friend Log', () => {
	const history = (userId: string, key: string, date = 0) => ({
		userId, rows: [{ key, type: 'Friend', displayName: userId, createdAt: timestampFromDate(new Date(date)), friendNumber: 7 }]
	});
	const snapshot = (ws: FakeSocket, ...histories: ReturnType<typeof history>[]) =>
		ws.receive({ message: { case: 'topicSnapshot', value: { subId: ws.lastSubId(), rev: 1n, payload: { case: 'friendLog', value: { histories } } } } });

	test('upstream #231 an empty display name keeps the friend id and event date', async () => {
		const { friendLogTopic } = await import('../live/topics/friend-log.svelte.js');
		const handle = friendLogTopic('usr_me');
		const ws = latest();
		ws.open();
		ws.hello(['friend_log']);
		const event = history('usr_missing', 'Friend:1', 123456);
		event.rows[0].displayName = '';
		snapshot(ws, event);
		expect(handle.value?.[0]).toMatchObject({ userId: 'usr_missing', createdAt: new Date(123456).toISOString() });
		handle.release();
	});

	test('a user history replaces all its rows and a gap or reconnect gets a new snapshot', async () => {
		const { friendLogTopic } = await import('../live/topics/friend-log.svelte.js');
		const handle = friendLogTopic('usr_me');
		let ws = latest();
		ws.open();
		ws.hello(['friend_log']);
		expect(ws.subscribes()[0].topic).toBe('friend_log');
		snapshot(ws, history('usr_a', 'Friend:1'), history('usr_b', 'Friend:2'), history('usr_c', 'Friend:3', 1));
		expect(handle.value?.map((r) => r.key)).toEqual(['Friend:3', 'Friend:2', 'Friend:1']);
		expect(handle.value?.[0]).toMatchObject({ userId: 'usr_c', friendNumber: 7, createdAt: new Date(1).toISOString() });
		const subId = ws.lastSubId();
		const payload = { case: 'friendLog' as const, value: { upserts: [history('usr_a', 'Friend:4')], removedUserIds: ['usr_b'] } };
		ws.receive({ message: { case: 'topicDelta', value: { subId, rev: 2n, payload } } });
		expect(handle.value?.map((r) => r.key)).toEqual(['Friend:3', 'Friend:4']);
		ws.receive({ message: { case: 'topicDelta', value: { subId, rev: 4n, payload } } });
		expect(ws.lastSubId()).not.toBe(subId);
		snapshot(ws, history('usr_new', 'Friend:5'));
		expect(handle.value?.map((r) => r.key)).toEqual(['Friend:5']);
		ws.drop();
		vi.advanceTimersByTime(1000);
		ws = latest();
		ws.open();
		ws.hello(['friend_log']);
		snapshot(ws);
		expect(handle.value).toEqual([]);
		handle.release();
	});

	test('the page and widget share a subscription and show a refusal', async () => {
		const { FriendLogTable } = await import('../live/topics/friend-log.svelte.js');
		const page = new FriendLogTable([], 'test', () => true);
		const widget = new FriendLogTable([], 'test', () => true);
		const stop = page.follow('usr_me');
		const release = widget.follow('usr_me');
		const ws = latest();
		ws.open();
		ws.hello(['friend_log']);
		expect(ws.subscribes()).toHaveLength(1);
		expect(page.loading).toBe(true);
		ws.receive({ message: { case: 'topicClosed', value: { subId: ws.lastSubId(), reason: TopicCloseReason.UNKNOWN_TOPIC } } });
		expect(page.closed && widget.closed).toBe(true);
		expect(page.loading).toBe(false);
		stop();
		release();
	});
});

describe('live hello', () => {
	test('announces every hello', () => {
		const heard = vi.fn();
		live.onHello(heard);
		const disconnect = live.connectLive();
		const ws = latest();
		ws.open();
		expect(heard).not.toHaveBeenCalled();
		ws.hello(['friends']);
		expect(heard).toHaveBeenCalledTimes(1);
		disconnect();
	});
});
