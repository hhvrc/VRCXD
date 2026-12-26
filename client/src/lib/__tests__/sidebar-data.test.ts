import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { create } from '@bufbuild/protobuf';
import { timestampFromDate } from '@bufbuild/protobuf/wkt';
import { NO_INSTANCE } from '../live/topics/current-instance.js';
import { DesktopChangedSchema, FriendshipChangedSchema, InstanceVisitChangedSchema, PresenceChangedSchema, ServerEventSchema, UserChangedSchema, type ServerEvent } from '../gen/vrcx_live_pb.js';

const get = vi.hoisted(() => vi.fn());
const put = vi.hoisted(() => vi.fn());
const post = vi.hoisted(() => vi.fn(async () => ({})));
vi.mock('#lib/api/client.js', async (original) => ({ ...(await original<typeof import('../api/client.js')>()), api: { get, post, put } }));
const toastError = vi.hoisted(() => vi.fn());
vi.mock('#lib/helpers/feedback.js', () => ({ toastError }));
const auth = vi.hoisted(() => ({ ownerUserId: 'usr_me' }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => ({ vrchatAuth: auth, ownPath: (rest = '') => `/1/accounts/${encodeURIComponent(auth.ownerUserId)}${rest}` }));

// The friends topic, handed in: it waits ('connecting') until the test sends a snapshot.
type Listener = (value: unknown, status: string) => void;
const topic = vi.hoisted(() => ({
	listeners: [] as Listener[],
	accounts: [] as string[],
	released: [] as string[],
	send(value: unknown, status = 'live') {
		for (const listener of this.listeners) listener(value, status);
	}
}));
vi.mock('#lib/live/topics/friends.svelte.js', () => ({
	friendsTopic: (account: string) => {
		topic.accounts.push(account);
		const mine: Listener[] = [];
		return {
			value: undefined,
			status: 'connecting',
			listen(listener: Listener) {
				mine.push(listener);
				topic.listeners.push(listener);
				listener(undefined, 'connecting');
				return () => {};
			},
			release() {
				topic.released.push(account);
				topic.listeners = topic.listeners.filter((l) => !mine.includes(l));
			}
		};
	}
}));

// The current instance topic, handed in the same way.
const instanceTopic = vi.hoisted(() => ({
	listeners: [] as Listener[],
	accounts: [] as string[],
	released: [] as string[],
	send(value: unknown, status = 'live') {
		for (const listener of this.listeners) listener(value, status);
	}
}));
vi.mock('#lib/live/topics/current-instance.svelte.js', () => ({
	currentInstanceTopic: (account: string) => {
		instanceTopic.accounts.push(account);
		const mine: Listener[] = [];
		return {
			value: undefined,
			status: 'connecting',
			listen(listener: Listener) {
				mine.push(listener);
				instanceTopic.listeners.push(listener);
				listener(undefined, 'connecting');
				return () => {};
			},
			release() {
				instanceTopic.released.push(account);
				instanceTopic.listeners = instanceTopic.listeners.filter((l) => !mine.includes(l));
			}
		};
	}
}));

const { sidebarData, FRIENDS_TOPIC_WAIT_MS } = await import('../people/sidebar-data.svelte.js');

const bob = { userId: 'usr_bob', displayName: 'Bob', state: 'offline', location: 'offline', platform: 'standalonewindows', friendNumber: 2 };
const alice = { userId: 'usr_alice', displayName: 'Alice', state: 'online', location: 'wrld_a:1', friendNumber: 1 };
const ev = (event: ServerEvent['event']) => create(ServerEventSchema, { at: timestampFromDate(new Date('2026-11-18T12:00:00Z')), event });

/** What the fake server answers, and how often each path was asked. The friend list is not among them: it has no REST read. */
function serve() {
	get.mockImplementation(async (path: string) => {
		if (path.endsWith('/favorites')) return { groups: [{ name: 'group_0', displayName: 'Best' }], favorites: [{ groupName: 'group_0', targetId: 'usr_bob' }] };
		if (path.endsWith('/favorites/local') || path.endsWith('/favorites/local/groups')) return [];
		if (path.endsWith('/me')) return { id: 'usr_me', displayName: 'Me', currentLocation: 'wrld_a:1' };
		if (path.endsWith('/group-instances')) return [];
		throw new Error(`unexpected ${path}`);
	});
}
const asked = (suffix: string) => get.mock.calls.filter(([path]) => (path as string).endsWith(suffix)).length;
const settle = async () => {
	for (let i = 0; i < 10; i++) await Promise.resolve();
};

let account = 0;
/** A fresh account (start() runs once per account), its first reads done, the friend list not yet delivered. */
async function startAccount() {
	auth.ownerUserId = `usr_me${++account}`;
	sidebarData.start();
	await settle();
	get.mockClear();
}

beforeEach(async () => {
	vi.useFakeTimers();
	// Each test an hour after the last: the store's debounces outlive a test and remember when they
	// last ran, which must not lie in this test's future.
	vi.setSystemTime(Date.now() + (account + 1) * 3_600_000);
	get.mockReset();
	serve();
	await startAccount();
});
afterEach(() => vi.useRealTimers());

const me = () => auth.ownerUserId;

describe('the friend list from the friends topic', () => {
	test('the snapshot is the list, and nothing reads friends over REST', async () => {
		const waiting = sidebarData.ensureFriends();
		expect(sidebarData.friendsLoaded).toBe(false);
		topic.send([alice, bob]);
		expect(await waiting).toHaveLength(2);
		expect(sidebarData.friendsLoaded).toBe(true);
		expect(sidebarData.onlineCount).toBe(1);
		expect(sidebarData.isFriend('usr_bob')).toBe(true);
		await vi.advanceTimersByTimeAsync(FRIENDS_TOPIC_WAIT_MS * 2);
		expect(asked('/friends')).toBe(0);
		expect(sidebarData.error).toBe('');
	});

	test('deltas replace the list; presence, status and friendship events read nothing and change nothing', async () => {
		topic.send([alice, bob]);
		topic.send([alice, { ...bob, state: 'online', location: 'wrld_b:2' }]);
		expect(sidebarData.friends[1]).toMatchObject({ state: 'online', location: 'wrld_b:2' });
		sidebarData.apply(ev({ case: 'presence', value: create(PresenceChangedSchema, { userId: 'usr_bob', state: 'offline', location: 'offline' }) }));
		sidebarData.apply(ev({ case: 'user', value: create(UserChangedSchema, { userId: 'usr_bob', changed: ['status'] }) }));
		sidebarData.apply(ev({ case: 'friendship', value: create(FriendshipChangedSchema, { ownerUserId: me(), friendUserId: 'usr_new', isFriend: true }) }));
		// The topic's row stands until the topic says otherwise.
		expect(sidebarData.friends[1]).toMatchObject({ state: 'online', location: 'wrld_b:2' });
		await vi.advanceTimersByTimeAsync(20_000);
		expect(get).not.toHaveBeenCalled();
	});

	test('no snapshot in time is said, with nothing read in its place; the snapshot coming clears it', async () => {
		await vi.advanceTimersByTimeAsync(FRIENDS_TOPIC_WAIT_MS - 1);
		expect(sidebarData.error).toBe('');
		await vi.advanceTimersByTimeAsync(1);
		expect(sidebarData.error).not.toBe('');
		expect(sidebarData.friendsLoaded).toBe(false);
		expect(get).not.toHaveBeenCalled();

		topic.send([alice]);
		expect(sidebarData.error).toBe('');
		expect(sidebarData.friends.map((f) => f.userId)).toEqual(['usr_alice']);
	});

	test('a list whose connection is lost stays, and is said to be waiting after the same time however often the retries fail', async () => {
		topic.send([alice]);
		topic.send([alice], 'connecting');
		await vi.advanceTimersByTimeAsync(FRIENDS_TOPIC_WAIT_MS - 1);
		topic.send([alice], 'connecting');
		expect(sidebarData.error).toBe('');
		await vi.advanceTimersByTimeAsync(1);
		expect(sidebarData.error).not.toBe('');
		expect(sidebarData.friends).toHaveLength(1);
		topic.send([alice, bob]);
		expect(sidebarData.error).toBe('');
		// A short loss is not worth a word.
		topic.send([alice, bob], 'connecting');
		await vi.advanceTimersByTimeAsync(1000);
		topic.send([alice, bob]);
		await vi.advanceTimersByTimeAsync(FRIENDS_TOPIC_WAIT_MS * 2);
		expect(sidebarData.error).toBe('');
	});

	test('the refresh button reads once, also when its own events asked for the same', async () => {
		post.mockImplementationOnce(async () => {
			sidebarData.apply(ev({ case: 'user', value: create(UserChangedSchema, { userId: me(), changed: ['status'] }) }));
			sidebarData.favoritesChanged();
			return {};
		});
		await sidebarData.refresh();
		await vi.advanceTimersByTimeAsync(20_000);
		expect([asked('/me'), asked('/favorites')]).toEqual([1, 1]);
	});

	test('a subscription the server refuses stops the wait: whoever waits for the list gets an empty one', async () => {
		const waiting = sidebarData.ensureFriends();
		topic.send(undefined, 'closed');
		expect(await waiting).toEqual([]);
		await vi.advanceTimersByTimeAsync(FRIENDS_TOPIC_WAIT_MS * 2);
		expect(sidebarData.error).toBe('');
	});

	test('the refresh button asks VRChat and leaves the list to the deltas', async () => {
		topic.send([alice]);
		await sidebarData.refresh();
		expect(asked('/friends')).toBe(0);
		expect(toastError).not.toHaveBeenCalled();
	});

	test('a refresh VRChat refuses says so and still reads what the server holds', async () => {
		const refused = new Error('VRChat is unreachable');
		post.mockRejectedValueOnce(refused);
		await sidebarData.refresh();
		expect(toastError).toHaveBeenCalledWith(refused);
		expect(asked('/me')).toBe(1);
		expect(sidebarData.refreshing).toBe(false);
	});

	test('another account releases the old topic, starts empty and follows its own', async () => {
		topic.send([alice]);
		const before = me();
		await startAccount();
		expect(topic.released).toContain(before);
		expect(topic.accounts[topic.accounts.length - 1]).toBe(me());
		expect(sidebarData.friends).toEqual([]);
		expect(sidebarData.friendsLoaded).toBe(false);
	});
});

describe('shared sidebar state without a topic yet', () => {
	test('loads once per account: starting again (the sidebar mounting again) reads nothing', async () => {
		sidebarData.start();
		sidebarData.start();
		await vi.advanceTimersByTimeAsync(1000);
		expect(get).not.toHaveBeenCalled();
	});

	test('a second ask while a read runs shares it', async () => {
		await Promise.all([sidebarData.loadMe(), sidebarData.loadMe(), sidebarData.loadMe()]);
		expect(asked('/me')).toBe(1);
	});

	test("your own visit reads you again, and nothing reads the game: a friend's visit elsewhere reads nothing", async () => {
		sidebarData.apply(ev({ case: 'visit', value: create(InstanceVisitChangedSchema, { userId: 'usr_bob', instanceLocation: 'wrld_z:9', joined: true, source: 'pipeline' }) }));
		await vi.advanceTimersByTimeAsync(20_000);
		expect(get).not.toHaveBeenCalled();
		sidebarData.apply(ev({ case: 'visit', value: create(InstanceVisitChangedSchema, { userId: me(), instanceLocation: 'wrld_a:1', joined: true, source: 'game_log' }) }));
		await vi.advanceTimersByTimeAsync(20_000);
		expect(asked('/me')).toBe(1);
		expect(asked('/game/instance')).toBe(0);
	});
});

describe('the game instance from the current instance topic', () => {
	const stay = (pcGame: boolean, ...ids: string[]) => ({ ...NO_INSTANCE, location: 'wrld_a:1', pcGame, players: ids.map((userId) => ({ userId })) });

	test("a PC game's stay is the game's instance with its players besides the account, and nothing is read over REST", async () => {
		expect(sidebarData.gameInstance.location).toBeNull();
		instanceTopic.send(stay(true, me(), 'usr_alice', 'usr_bob'));
		expect(sidebarData.gameInstance.location).toBe('wrld_a:1');
		expect([...sidebarData.gameInstance.playerIds]).toEqual(['usr_alice', 'usr_bob']);
		// A friend VRChat hides the location of counts as being there.
		expect(sidebarData.sameInstanceLocation({ userId: 'usr_bob', location: 'private' })).toBe('wrld_a:1');
		expect(sidebarData.sameInstanceLocation({ userId: 'usr_carol', location: 'private' })).toBe('private');
		await vi.advanceTimersByTimeAsync(20_000);
		expect(asked('/game/instance')).toBe(0);
	});

	test("deltas move players in and out as the topic says; a visit event moves none by itself", async () => {
		instanceTopic.send(stay(true, me(), 'usr_alice'));
		sidebarData.apply(ev({ case: 'visit', value: create(InstanceVisitChangedSchema, { userId: 'usr_bob', instanceLocation: 'wrld_a:1', joined: true, source: 'game_log' }) }));
		expect([...sidebarData.gameInstance.playerIds]).toEqual(['usr_alice']);
		instanceTopic.send(stay(true, me(), 'usr_alice', 'usr_bob'));
		expect([...sidebarData.gameInstance.playerIds]).toEqual(['usr_alice', 'usr_bob']);
		instanceTopic.send(stay(true, me(), 'usr_bob'));
		expect([...sidebarData.gameInstance.playerIds]).toEqual(['usr_bob']);
	});

	test("VRChat's own location is no game instance, and the PC game ending clears it", () => {
		instanceTopic.send(stay(false, me()));
		expect(sidebarData.gameInstance).toEqual({ location: null, playerIds: new Set() });
		instanceTopic.send(stay(true, me(), 'usr_alice'));
		expect(sidebarData.gameInstance.location).toBe('wrld_a:1');
		instanceTopic.send(stay(false, me()));
		expect(sidebarData.gameInstance).toEqual({ location: null, playerIds: new Set() });
	});

	test('another account releases the old instance topic and starts empty', async () => {
		instanceTopic.send(stay(true, me(), 'usr_alice'));
		const before = me();
		await startAccount();
		expect(instanceTopic.released).toContain(before);
		expect(instanceTopic.accounts[instanceTopic.accounts.length - 1]).toBe(me());
		expect(sidebarData.gameInstance).toEqual({ location: null, playerIds: new Set() });
	});
});

describe('shared sidebar state without a topic yet (continued)', () => {
	test('your own profile keeps being read under a steady stream of changes: at least every 10 seconds', async () => {
		for (let i = 0; i < 25; i++) {
			sidebarData.apply(ev({ case: 'user', value: create(UserChangedSchema, { userId: me(), changed: ['status'] }) }));
			await vi.advanceTimersByTimeAsync(1000);
		}
		expect(asked('/me')).toBe(2);
	});

	test('a reconnect leaves the friends to the topic and reads the rest once', async () => {
		topic.send([alice]);
		sidebarData.resync();
		await vi.advanceTimersByTimeAsync(5000);
		expect(asked('/friends')).toBe(0);
		for (const path of ['/favorites', '/me', '/group-instances']) expect(asked(path)).toBe(1);
		// The game's instance is the topic's, which subscribes again by itself.
		expect(asked('/game/instance')).toBe(0);
	});

	test('an event read again while an older read runs gets a read of its own after it', async () => {
		let release: (value: unknown) => void = () => {};
		get.mockImplementationOnce(() => new Promise((resolve) => (release = resolve)));
		void sidebarData.loadMe();
		await settle();
		const fresh = sidebarData.loadMe(true);
		release({ id: 'usr_me', displayName: 'Me' });
		await fresh;
		expect(asked('/me')).toBe(2);
	});
});

test('repeated reconnects during a slow read share one trailing read per resource', async () => {
	const slow = Promise.withResolvers<unknown>();
	get.mockImplementation(async (path: string) => {
		await slow.promise;
		return path.endsWith('/me') ? { currentLocation: 'wrld_new:1' } : path.endsWith('/favorites') ? { groups: [], favorites: [] } : [];
	});
	sidebarData.resync();
	await settle();
	for (let i = 0; i < 10; i++) sidebarData.resync();
	slow.resolve({});
	await Promise.all([sidebarData.loadMe(), sidebarData.loadFavorites(), sidebarData.loadGroupInstances()]);
	for (const path of ['/favorites', '/favorites/local', '/me', '/group-instances']) expect(asked(path)).toBe(2);
	expect(sidebarData.currentLocation).toBe('wrld_new:1');
});

test('logout cancels queued reads and a return to the same account rejects late writes and reads', async () => {
	const original = me();
	const slow = Promise.withResolvers<unknown>();
	get.mockReturnValueOnce(slow.promise);
	put.mockReturnValueOnce(slow.promise);
	const load = sidebarData.loadMe();
	const save = sidebarData.saveOptions({ allowAvatarCopying: true });
	await settle();
	sidebarData.loadMe(true);
	auth.ownerUserId = '';
	sidebarData.start();
	expect(sidebarData.me).toBeNull();
	expect(await sidebarData.ensureFriends()).toEqual([]);
	expect(sidebarData.groups).toEqual([]);
	expect(topic.released).toContain(original);
	auth.ownerUserId = original;
	sidebarData.start();
	await settle();
	slow.resolve({ displayName: 'stale' });
	await Promise.all([load, save]);
	expect(sidebarData.me?.displayName).toBe('Me');
	expect(asked('/me')).toBe(2);
});

test('a read started before a saved edit cannot undo it', async () => {
	const slow = Promise.withResolvers<unknown>();
	get.mockReturnValueOnce(slow.promise);
	const load = sidebarData.loadMe();
	await settle();
	put.mockResolvedValueOnce({ displayName: 'updated' });
	await sidebarData.saveMe({ status: 'busy' });
	slow.resolve({ displayName: 'old', currentLocation: 'wrld_moved:1' });
	await load;
	// The edit's answer has no location, so where the read found the account still counts.
	expect(sidebarData.me).toMatchObject({ displayName: 'updated', currentLocation: 'wrld_moved:1' });
	expect(sidebarData.currentLocation).toBe('wrld_moved:1');
});

test('only the selected desktop can trigger an own location refresh', async () => {
	sidebarData.apply(ev({ case: 'desktop', value: create(DesktopChangedSchema, { clientId: 'pc-unrelated' }) }));
	await vi.advanceTimersByTimeAsync(2000);
	expect(asked('/me')).toBe(0);
	sidebarData.gameChanged();
	sidebarData.gameChanged();
	await vi.advanceTimersByTimeAsync(2000);
	expect(asked('/me')).toBe(1);
});
