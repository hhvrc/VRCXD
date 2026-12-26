import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { create, fromBinary, toBinary, type MessageInitShape } from '@bufbuild/protobuf';
import { timestampFromDate } from '@bufbuild/protobuf/wkt';
import {
	ClientMessageSchema,
	CurrentInstancePlayerSchema,
	CurrentInstanceSchema,
	CurrentInstanceWorldSchema,
	ServerMessageSchema,
	TopicCloseReason,
	type ClientMessage,
	type CurrentInstance as CurrentInstanceMessage,
	type CurrentInstancePlayer as CurrentInstancePlayerMessage,
	type Subscribe
} from '../gen/vrcx_live_pb.js';
import { applyCurrentInstanceDelta, applyCurrentInstanceSnapshot, gameInstanceOf, NO_INSTANCE, playerFromEntry, playersByGroup, type CurrentInstance } from '../live/topics/current-instance.js';

vi.mock('#lib/api/client.js', () => ({ mediaCookie: { isReady: () => true, ensure: async () => {}, forget: () => {} }, stopSharingGets: () => {} }));

const HERE = 'wrld_club:1~region(eu)';
const THERE = 'wrld_bar:7~region(eu)';

const at = (minute: number, second = 0) => timestampFromDate(new Date(Date.UTC(2026, 10, 25, 12, minute, second)));
const player = (userId: string, minute: number, more: MessageInitShape<typeof CurrentInstancePlayerSchema> = {}) =>
	create(CurrentInstancePlayerSchema, { userId, displayName: userId, joinedAt: at(minute), trustLevel: 'Visitor', developerType: 'none', status: 'active', ...more });
const instance = (location: string, minute: number, worldName = '', more: MessageInitShape<typeof CurrentInstanceSchema> = {}) =>
	create(CurrentInstanceSchema, {
		location,
		joinedAt: location ? at(minute) : undefined,
		world: worldName ? create(CurrentInstanceWorldSchema, { id: location.split(':')[0], name: worldName }) : undefined,
		...more
	} as MessageInitShape<typeof CurrentInstanceSchema>);

type Payload<T> = { instance?: CurrentInstanceMessage } & T;
const snapshot = (value: Payload<{ players: CurrentInstancePlayerMessage[] }>) => applyCurrentInstanceSnapshot({ case: 'currentInstance', value } as never)!;
const delta = (state: CurrentInstance, value: Payload<{ upserts?: CurrentInstancePlayerMessage[]; removedUserIds?: string[] }>) =>
	applyCurrentInstanceDelta(state, { case: 'currentInstance', value: { upserts: [], removedUserIds: [], ...value } } as never);
const ids = (state: CurrentInstance | undefined) => state?.players.map((p) => p.userId);

// The topic's payloads as what GET player-list returns.
describe('current instance topic codec', () => {
	test('a snapshot becomes the REST shape: empty strings and unset times are null', () => {
		const state = snapshot({
			instance: instance(HERE, 0, 'Club', {
				world: {
					id: 'wrld_club',
					name: 'Club',
					description: 'A club',
					authorId: 'usr_author',
					authorName: 'Author',
					imageUrl: 'https://img.test/full.png',
					thumbnailImageUrl: 'https://img.test/thumb.png',
					releaseStatus: 'public',
					tags: ['system_approved'],
					platforms: ['standalonewindows', 'android'],
					capacity: 32,
					recommendedCapacity: 16,
					createdAt: at(1),
					isHome: true
				}
			}),
			players: [
				player('usr_alice', 1, {
					displayName: 'Alice',
					trustLevel: 'Trusted User',
					tags: ['system_trust_trusted', 'language_eng'],
					status: 'join me',
					statusDescription: 'dancing',
					thumbnailImageUrl: 'https://img.test/alice.png',
					bioLinks: ['https://example.com/alice'],
					note: 'a note',
					memo: 'a memo',
					platform: 'android',
					isFriend: true,
					isMuted: true,
					ageVerified: true,
					sharedGroups: [{ id: 'grp_1', name: 'Club' }]
				})
			]
		});
		expect(state).toEqual({
			location: HERE,
			pcGame: false,
			joinedAt: '2026-11-25T12:00:00.000Z',
			world: {
				id: 'wrld_club',
				name: 'Club',
				description: 'A club',
				authorId: 'usr_author',
				authorName: 'Author',
				imageUrl: 'https://img.test/full.png',
				thumbnailImageUrl: 'https://img.test/thumb.png',
				releaseStatus: 'public',
				tags: ['system_approved'],
				platforms: ['standalonewindows', 'android'],
				capacity: 32,
				recommendedCapacity: 16,
				createdAt: '2026-11-25T12:01:00.000Z',
				updatedAt: null,
				isHome: true
			},
			players: [
				{
					userId: 'usr_alice',
					displayName: 'Alice',
					joinedAt: '2026-11-25T12:01:00.000Z',
					trustLevel: 'Trusted User',
					tags: ['system_trust_trusted', 'language_eng'],
					developerType: 'none',
					status: 'join me',
					statusDescription: 'dancing',
					thumbnailImageUrl: 'https://img.test/alice.png',
					bioLinks: ['https://example.com/alice'],
					note: 'a note',
					memo: 'a memo',
					platform: 'android',
					isFriend: true,
					isBlocked: false,
					isMuted: true,
					isAvatarInteractionDisabled: false,
					ageVerified: true,
					sharedGroups: [{ id: 'grp_1', name: 'Club' }]
				}
			]
		});
		const bare = playerFromEntry(player('usr_bare', 2));
		expect([bare.statusDescription, bare.thumbnailImageUrl, bare.note, bare.memo, bare.platform]).toEqual([null, null, null, null, null]);
		// A world the server has only a name for: no capacity is not a capacity of zero.
		expect(snapshot({ instance: instance(HERE, 0, 'Club'), players: [] }).world).toMatchObject({ capacity: null, recommendedCapacity: null, description: null });
	});

	test('an account in no instance is a null location, no world and no players', () => {
		expect(snapshot({ instance: instance('', 0), players: [] })).toEqual(NO_INSTANCE);
		expect(snapshot({ players: [] })).toEqual(NO_INSTANCE);
	});

	test("the players are as sent, and another topic's payload is not ours", () => {
		expect(ids(snapshot({ instance: instance(HERE, 0), players: [player('usr_b', 1), player('usr_a', 2)] }))).toEqual(['usr_b', 'usr_a']);
		expect(applyCurrentInstanceSnapshot({ case: 'friends', value: { friends: [] } } as never)).toBeUndefined();
		expect(applyCurrentInstanceDelta(NO_INSTANCE, { case: 'friends', value: { upserts: [], removedUserIds: [] } } as never)).toBeUndefined();
	});

	test('a delta replaces, adds and removes rows, keeps joined order and leaves the instance alone', () => {
		const state = snapshot({ instance: instance(HERE, 0, 'Club'), players: [player('usr_me', 0), player('usr_b', 1), player('usr_c', 2)] });
		const next = delta(state, { upserts: [player('usr_d', 3), player('usr_b', 1, { isFriend: true })], removedUserIds: ['usr_c'] })!;
		expect(next.players.map((p) => [p.userId, p.isFriend])).toEqual([['usr_me', false], ['usr_b', true], ['usr_d', false]]);
		expect([next.location, next.joinedAt, next.world]).toEqual([state.location, state.joinedAt, state.world]);
		expect(next).not.toBe(state);
		// Two who joined at the same instant are ordered by id, as the server orders them.
		expect(ids(delta(state, { upserts: [player('usr_a', 1)] }))).toEqual(['usr_me', 'usr_a', 'usr_b', 'usr_c']);
	});

	test('the same instance with its world changed replaces the instance and keeps the same players', () => {
		const state = snapshot({ instance: instance(HERE, 0, 'Club'), players: [player('usr_me', 0)] });
		const next = delta(state, { instance: instance(HERE, 0, 'Club', { world: { id: 'wrld_club', name: 'Club', isHome: true } }) })!;
		expect(next.world?.isHome).toBe(true);
		expect(next.players).toBe(state.players);
	});

	test('entering another instance replaces the instance, drops who stayed behind and moves the rest', () => {
		const state = snapshot({ instance: instance(HERE, 0, 'Club'), players: [player('usr_me', 0), player('usr_b', 1), player('usr_c', 2)] });
		const next = delta(state, { instance: instance(THERE, 10, 'Bar'), upserts: [player('usr_me', 10), player('usr_c', 9)], removedUserIds: ['usr_b'] })!;
		expect([next.location, next.joinedAt, next.world?.name]).toEqual([THERE, '2026-11-25T12:10:00.000Z', 'Bar']);
		expect(next.players.map((p) => [p.userId, p.joinedAt])).toEqual([['usr_c', '2026-11-25T12:09:00.000Z'], ['usr_me', '2026-11-25T12:10:00.000Z']]);
	});

	test('leaving the game is the empty instance and everyone removed', () => {
		const state = snapshot({ instance: instance(HERE, 0, 'Club'), players: [player('usr_me', 0), player('usr_b', 1)] });
		expect(delta(state, { instance: instance('', 0), removedUserIds: ['usr_me', 'usr_b'] })).toEqual(NO_INSTANCE);
	});

	test('pc_game comes with the instance: a snapshot says it, a delta with an instance replaces it, one without leaves it', () => {
		const state = snapshot({ instance: instance(HERE, 0, 'Club', { pcGame: true }), players: [player('usr_me', 0), player('usr_b', 1)] });
		expect(state.pcGame).toBe(true);
		expect(delta(state, { upserts: [player('usr_c', 2)] })!.pcGame).toBe(true);
		// The same location, but no PC game keeps the stay open any more.
		const moved = delta(state, { instance: instance(HERE, 0, 'Club', { pcGame: false }) })!;
		expect(moved.pcGame).toBe(false);
		expect(moved.players).toBe(state.players);
		expect(delta(moved, { instance: instance(HERE, 0, 'Club', { pcGame: true }) })!.pcGame).toBe(true);
		expect(snapshot({ players: [] }).pcGame).toBe(false);
	});

	test("the game's instance is the PC game's stay without the account itself, and nothing for VRChat's own location", () => {
		const players = [player('usr_me', 0, { isFriend: true }), player('usr_b', 1, { isFriend: true }), player('usr_c', 2)];
		const game = gameInstanceOf(snapshot({ instance: instance(HERE, 0, 'Club', { pcGame: true }), players }), 'usr_me');
		expect(game.location).toBe(HERE);
		expect(game.friendIds).toEqual(new Set(['usr_b']));
		const playing = instance(HERE, 0, 'Club', { pcGame: true });
		expect(gameInstanceOf(snapshot({ instance: playing, players: [] }), 'usr_me').friendIds).toBeUndefined();
		expect(gameInstanceOf(snapshot({ instance: playing, players: [players[0]] }), 'usr_me').friendIds).toEqual(new Set());
		expect([...game.playerIds]).toEqual(['usr_b', 'usr_c']);
		// Without a PC game the location is VRChat's and the list is the account alone, as GET game/instance had it.
		const vrchat = gameInstanceOf(snapshot({ instance: instance(HERE, 0, 'Club'), players: [player('usr_me', 0)] }), 'usr_me');
		expect(vrchat.location).toBeNull();
		expect(vrchat.playerIds.size).toBe(0);
		expect(gameInstanceOf(NO_INSTANCE, 'usr_me')).toEqual({ location: null, playerIds: new Set() });
	});

	test('an empty delta leaves the same object', () => {
		const state = snapshot({ instance: instance(HERE, 0), players: [player('usr_me', 0)] });
		expect(delta(state, {})).toBe(state);
	});
});

// The browser's WebSocket, driven by the test (as in live-topics.test.ts).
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
	receive(message: Parameters<typeof create<typeof ServerMessageSchema>>[1]) {
		const bytes = toBinary(ServerMessageSchema, create(ServerMessageSchema, message));
		this.onmessage?.({ data: bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) as ArrayBuffer });
	}
	drop(code = 1006) {
		this.onclose?.({ code });
	}
	/** Opens and says hello, as the server does on every connection. */
	ready() {
		this.onopen?.();
		this.receive({ message: { case: 'hello', value: { protocolVersion: 1, serverVersion: 'test', topics: ['current_instance'] } } });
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
	snapshot(subId: number, rev: bigint, location: string, players: CurrentInstancePlayerMessage[]) {
		this.receive({ message: { case: 'topicSnapshot', value: { subId, rev, payload: { case: 'currentInstance', value: { instance: instance(location, 0, location ? 'Club' : ''), players } } } } });
	}
	delta(subId: number, rev: bigint, upserts: CurrentInstancePlayerMessage[], removedUserIds: string[] = [], moved?: CurrentInstanceMessage) {
		this.receive({ message: { case: 'topicDelta', value: { subId, rev, payload: { case: 'currentInstance', value: { instance: moved, upserts, removedUserIds } } } } });
	}
}

const latest = () => FakeSocket.all[FakeSocket.all.length - 1];

// The store over the socket: the stream's rules (order, gaps, reconnects, refusals) hold for this
// topic's payloads, and a view says so while nothing has come.
describe('current instance store', () => {
	let store: typeof import('../live/topics/current-instance.svelte.js');

	beforeEach(async () => {
		vi.useFakeTimers();
		vi.resetModules();
		FakeSocket.all = [];
		vi.stubGlobal('WebSocket', FakeSocket);
		vi.stubGlobal('location', { href: 'http://vrcx.test/' });
		store = await import('../live/topics/current-instance.svelte.js');
	});

	afterEach(() => {
		vi.advanceTimersByTime(10_000);
		vi.unstubAllGlobals();
		vi.useRealTimers();
	});

	test('subscribes for the account, takes the snapshot and applies deltas in order', () => {
		const handle = store.currentInstanceTopic('usr_me');
		const ws = latest();
		ws.ready();
		expect(ws.subscribes()).toEqual([expect.objectContaining({ topic: 'current_instance', accountId: 'usr_me' })]);
		expect(handle.status).toBe('connecting');

		const sub = ws.lastSubId();
		ws.snapshot(sub, 1n, HERE, [player('usr_me', 0)]);
		expect(handle.status).toBe('live');
		expect([handle.value?.location, ids(handle.value)]).toEqual([HERE, ['usr_me']]);

		ws.delta(sub, 2n, [player('usr_b', 1)]);
		ws.delta(sub, 3n, [player('usr_c', 2)], ['usr_b']);
		expect(ids(handle.value)).toEqual(['usr_me', 'usr_c']);
		ws.delta(sub, 4n, [player('usr_me', 10)], ['usr_c'], instance(THERE, 10, 'Bar'));
		expect([handle.value?.location, handle.value?.world?.name, ids(handle.value)]).toEqual([THERE, 'Bar', ['usr_me']]);
		handle.release();
		expect(ws.unsubscribes()).toEqual([sub]);
	});

	test('a delta whose rev is not the next one is dropped and the topic subscribed again', () => {
		const handle = store.currentInstanceTopic('usr_me');
		const ws = latest();
		ws.ready();
		const first = ws.lastSubId();
		ws.snapshot(first, 1n, HERE, [player('usr_me', 0)]);
		ws.delta(first, 3n, [player('usr_gap', 2)]);
		// Not applied; a new subscription replaces the old one, and what is shown stays meanwhile.
		expect(ids(handle.value)).toEqual(['usr_me']);
		expect(ws.unsubscribes()).toEqual([first]);
		const second = ws.lastSubId();
		expect(second).not.toBe(first);
		// The old stream's stragglers are ignored; the new snapshot replaces the copy.
		ws.delta(first, 4n, [player('usr_old', 9)]);
		ws.snapshot(second, 1n, HERE, [player('usr_me', 0), player('usr_missed', 1), player('usr_gap', 2)]);
		expect(ids(handle.value)).toEqual(['usr_me', 'usr_missed', 'usr_gap']);
		handle.release();
	});

	test('a reconnect subscribes again and the fresh snapshot replaces the copy', () => {
		const handle = store.currentInstanceTopic('usr_me');
		let ws = latest();
		ws.ready();
		ws.snapshot(ws.lastSubId(), 1n, HERE, [player('usr_me', 0), player('usr_b', 1)]);
		ws.drop();
		vi.advanceTimersByTime(1000);
		ws = latest();
		ws.ready();
		expect(ws.subscribes()).toHaveLength(1);
		// The account moved while the socket was down: nothing of the old instance is kept.
		ws.snapshot(ws.lastSubId(), 1n, THERE, [player('usr_me', 10)]);
		expect([handle.value?.location, ids(handle.value)]).toEqual([THERE, ['usr_me']]);
		handle.release();
	});

	test('an overflow subscribes again after a wait; a refusal closes it for good', () => {
		const handle = store.currentInstanceTopic('usr_me');
		const ws = latest();
		ws.ready();
		const first = ws.lastSubId();
		ws.snapshot(first, 1n, HERE, [player('usr_me', 0)]);
		ws.receive({ message: { case: 'topicClosed', value: { subId: first, reason: TopicCloseReason.OVERFLOW } } });
		vi.advanceTimersByTime(1000);
		expect(ws.subscribes()).toHaveLength(2);
		ws.receive({ message: { case: 'topicClosed', value: { subId: ws.lastSubId(), reason: TopicCloseReason.UNKNOWN_ACCOUNT } } });
		expect(handle.status).toBe('closed');
		vi.advanceTimersByTime(5000);
		expect(ws.subscribes()).toHaveLength(2);
		handle.release();
	});

	test('a view says it is waiting when the socket has not delivered, and shows the instance once it has', () => {
		const view = new store.CurrentInstanceView();
		const stop = view.follow('usr_me');
		// Not known yet: neither an instance nor "in no instance", and not said to be late either.
		expect([view.loaded, view.waiting, view.instance]).toEqual([false, false, NO_INSTANCE]);
		vi.advanceTimersByTime(store.CURRENT_INSTANCE_WAIT_MS);
		expect([view.loaded, view.waiting]).toEqual([false, true]);

		const ws = latest();
		ws.ready();
		ws.snapshot(ws.lastSubId(), 1n, '', []);
		// In no instance, and that is the server's word for it.
		expect([view.loaded, view.waiting, view.instance]).toEqual([true, false, NO_INSTANCE]);
		ws.delta(ws.lastSubId(), 2n, [player('usr_me', 0)], [], instance(HERE, 0, 'Club'));
		expect([view.instance.location, ids(view.instance)]).toEqual([HERE, ['usr_me']]);

		stop();
		expect([view.loaded, view.instance]).toEqual([false, NO_INSTANCE]);
		expect(ws.unsubscribes()).toHaveLength(1);
	});

	test('a view whose connection was lost keeps the instance but says it is waiting, until the next snapshot', () => {
		const view = new store.CurrentInstanceView();
		const stop = view.follow('usr_me');
		const first = latest();
		first.ready();
		first.snapshot(first.lastSubId(), 1n, HERE, [player('usr_me', 0)]);
		first.drop();
		vi.advanceTimersByTime(store.CURRENT_INSTANCE_WAIT_MS - 1);
		expect(view.waiting).toBe(false);
		latest().drop();
		vi.advanceTimersByTime(1);
		expect([view.waiting, view.instance.location]).toEqual([true, HERE]);
		vi.advanceTimersByTime(5000);
		const ws = latest();
		ws.ready();
		ws.snapshot(ws.lastSubId(), 1n, THERE, [player('usr_me', 0)]);
		expect([view.waiting, view.instance.location]).toEqual([false, THERE]);
		stop();
	});

	test('a view of a refused subscription is not waiting: no instance will come', () => {
		const view = new store.CurrentInstanceView();
		const stop = view.follow('usr_gone');
		const ws = latest();
		ws.ready();
		ws.receive({ message: { case: 'topicClosed', value: { subId: ws.lastSubId(), reason: TopicCloseReason.UNKNOWN_ACCOUNT } } });
		vi.advanceTimersByTime(store.CURRENT_INSTANCE_WAIT_MS);
		expect([view.loaded, view.waiting]).toEqual([false, false]);
		stop();
	});
});

test('upstream #1713 filtering known shared groups follows players leaving the instance', () => {
	const a = playerFromEntry(player('usr_a', 0, { sharedGroups: [{ id: 'grp_a', name: 'A' }] }));
	const b = playerFromEntry(player('usr_b', 1));
	expect(playersByGroup([a, b], 'grp_a').rows).toEqual([a]);
	expect(playersByGroup([b], 'grp_a')).toEqual({ groups: [], groupId: '', rows: [b] });
});
