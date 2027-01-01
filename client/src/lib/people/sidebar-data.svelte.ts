import { loadFriendGroups, type FriendGroup } from '#lib/people/friend-groups.js';
import { isRealInstance } from '#lib/instances/location.js';
import { accountPath, api } from '#lib/api/client.js';
import type { Friend } from '#lib/api/types.js';
import type { ServerEvent } from '#lib/gen/vrcx_live_pb.js';
import { debounce } from '#lib/helpers/debounce.js';
import { toastError } from '#lib/helpers/feedback.js';
import { planSidebarEvent, type SidebarPlan } from '#lib/people/sidebar-events.js';
import { m } from '#lib/paraglide/messages.js';
import { sidebarSettings } from '#lib/settings/sidebar-settings.svelte.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { friendsTopic } from '#lib/live/topics/friends.svelte.js';
import { currentInstanceTopic } from '#lib/live/topics/current-instance.svelte.js';
import { gameInstanceOf, type CurrentInstance, type GameInstance } from '#lib/live/topics/current-instance.js';
import type { TopicHandle } from '#lib/api/topics.svelte.js';

// What the right-hand sidebar shows: friends with their favorite groups, the account itself, and
// open instances in the account's groups (the original refreshes these every five minutes).
export type Me = {
	id: string;
	displayName: string;
	iconFrame?: string;
	status: string;
	statusDescription: string;
	statusHistory: string[];
	isBoopingEnabled: boolean;
	imageUrl?: string | null;
	location?: string | null;
	travelingToLocation?: string | null;
	platform?: string | null;
	currentLocation?: string | null;
	isVrcPlus?: boolean;
	currentAvatar?: string | null;
	hasSharedConnectionsOptOut?: boolean;
	hasDiscordFriendsOptOut?: boolean;
	allowAvatarCopying?: boolean;
	ageVerified?: boolean;
	ageVerificationStatus?: string | null;
	homeLocation?: string | null;
	fallbackAvatar?: string | null;
	accountStanding?: string;
};
export type GroupInstance = { location: string; groupId: string; groupName: string; groupIconUrl?: string | null; userCount: number; capacity: number; ageGate: boolean };

// One copy for the whole app: the sidebar, Friends Locations, the feed's menus, the user dialog,
// the notifications and the wrist overlay all read these. start() loads them once per account and
// keeps them current from the live socket (sidebar-live.ts), so a page or the sidebar mounting
// again reads them as they are instead of asking the server again.
//
// The game's instance and its players come from the current_instance topic the same way.
//
// The friend list comes from the live socket's friends topic: a snapshot and then the server's
// deltas. There is no other way it is read. The web client and the server are released together,
// so there is no server without the topic to fall back for; and a socket that will not come up
// leaves nothing here live anyway, so that is said (error) instead of showing a list as if it were
// current.

/** How long the friend list may wait for the topic's snapshot, the first or the one after a lost connection, before the wait is said to be a problem. */
export const FRIENDS_TOPIC_WAIT_MS = 4000;

class SidebarData {
	friends = $state.raw<Friend[]>([]);
	groups = $state.raw<FriendGroup[]>([]);
	me = $state.raw<Me | null>(null);
	groupInstances = $state.raw<GroupInstance[]>([]);
	currentLocation = $state<string | null>(null);
	/** The game's instance by the desktop app's game log and who is in it: the original's lastLocation.friendList. */
	gameInstance = $state.raw<GameInstance>({ location: null, playerIds: new Set() });
	/** The friend list has come for this account (Friends Locations shows its spinner until then). */
	friendsLoaded = $state(false);
	refreshing = $state(false);
	error = $state('');

	/** The account the data above belongs to. */
	#owner = '';
	#running = new Map<string, { done: Promise<void>; again: boolean }>();
	#session = 0;
	#profileVersion = 0;
	#edit = 0;
	#ids: { of: Friend[]; ids: Set<string> } = { of: [], ids: new Set() };
	/** The friends topic for #owner, while held. */
	#topic: TopicHandle<Friend[]> | undefined;
	/** The current instance topic for #owner, while held. */
	#instanceTopic: TopicHandle<CurrentInstance> | undefined;
	#topicWait: ReturnType<typeof setTimeout> | undefined;
	/** Settles once the friend list is first there for #owner, or the server said it never will be. */
	#friendsReady: { promise: Promise<void>; resolve: () => void } = SidebarData.#deferred();

	static #deferred() {
		let resolve = () => {};
		const promise = new Promise<void>((r) => (resolve = r));
		return { promise, resolve };
	}

	// Reads the events can't stand in for, held while events keep coming but run at least every
	// 10 seconds (the original's friend store has no such reads: its pipeline events carry the users).
	#reloadFavorites = debounce(() => this.loadFavorites(true), { wait: 1500, maxWait: 10_000 });
	#reloadMe = debounce(() => this.loadMe(true), { wait: 1500, maxWait: 10_000 });
	#reloadGroups = debounce(() => this.loadGroupInstances(true), { wait: 1500, maxWait: 10_000 });

	/** The favorite groups the sidebar shows, all of them when none are picked: the original's VIP groups. */
	get vipGroups() {
		const picked = sidebarSettings.favoriteGroups;
		return this.groups.filter((g) => !picked.length || picked.includes(g.key));
	}

	/** Friends in those groups: the original's isVIP. */
	get vipIds() {
		return new Set(this.vipGroups.flatMap((g) => [...g.members]));
	}

	get onlineCount() {
		return this.friends.filter((f) => f.state === 'online').length;
	}

	isFriend(userId: string | undefined): boolean {
		if (!userId) return false;
		if (this.#ids.of !== this.friends) this.#ids = { of: this.friends, ids: new Set(this.friends.map((f) => f.userId)) };
		return this.#ids.ids.has(userId);
	}

	/**
	 * Loads everything for the signed-in account the first time, and again only when the account
	 * changes. Safe to call from every page and component that reads this; the live socket keeps it
	 * current afterwards.
	 */
	start(): void {
		const owner = vrchatAuth.ownerUserId;
		if ((owner ?? '') === this.#owner) return;
		this.#reset(owner ?? '');
		if (!owner) return;
		this.#followFriends(owner);
		this.#followInstance(owner);
		void this.loadFavorites();
		void this.loadMe();
		void this.loadGroupInstances();
	}

	/** The friend list once it has come: what a page that only looks friends up waits for. */
	async ensureFriends(): Promise<Friend[]> {
		this.start();
		if (this.#owner && !this.friendsLoaded) await this.#friendsReady.promise;
		return this.friends;
	}

	/** What a live event changes: applied here when the event carries it, read again (debounced) otherwise. */
	apply(event: ServerEvent): SidebarPlan {
		const owner = vrchatAuth.ownerUserId;
		if (!owner || owner !== this.#owner) return {};
		const plan = planSidebarEvent(event, { owner });
		if (plan.favorites) this.#reloadFavorites();
		if (plan.me) this.#reloadMe();
		if (plan.groups) this.#reloadGroups();
		return plan;
	}

	/** The live socket came back: whatever changed while it was down was never seen, so read it all once. */
	resync(): void {
		if (!vrchatAuth.ownerUserId || vrchatAuth.ownerUserId !== this.#owner) return;
		for (const held of [this.#reloadFavorites, this.#reloadMe, this.#reloadGroups]) held.cancel();
		// The friends and current instance topics subscribe again on the new connection and their snapshots replace what they held.
		void this.loadFavorites(true);
		void this.loadMe(true);
		void this.loadGroupInstances(true);
	}

	/** Only the selected PC starting or stopping can change the profile's location. */
	gameChanged() {
		if (this.#owner && this.#owner === vrchatAuth.ownerUserId) this.#reloadMe();
	}

	/** Friend favorites were changed from this app (the favorites pages, a user's favorite button). */
	favoritesChanged(): void {
		this.#reloadFavorites();
	}

	#reset(owner: string) {
		this.#owner = owner;
		this.#session++;
		this.refreshing = false;
		this.#stopWaiting();
		this.#topic?.release();
		this.#topic = undefined;
		this.#friendsReady.resolve();
		this.#friendsReady = SidebarData.#deferred();
		this.#instanceTopic?.release();
		this.#instanceTopic = undefined;
		this.#running.clear();
		for (const held of [this.#reloadFavorites, this.#reloadMe, this.#reloadGroups]) held.cancel();
		this.friends = [];
		this.groups = [];
		this.me = null;
		this.groupInstances = [];
		this.currentLocation = null;
		this.gameInstance = { location: null, playerIds: new Set() };
		this.friendsLoaded = false;
		this.error = '';
	}

	/**
	 * One read of a kind at a time: a second ask while one runs shares it, unless it must see
	 * something newer than that read (`fresh`: an event said it changed), which runs once more after
	 * it. What comes back for an account that is no longer signed in is dropped.
	 */
	#once(key: string, fresh: boolean, work: (owner: string, current: () => boolean) => Promise<void>): Promise<void> {
		const owner = vrchatAuth.ownerUserId;
		if (!owner) return Promise.resolve();
		// A read asked for before anything started (a dialog opened first) starts it all.
		this.start();
		const running = this.#running.get(key);
		if (running) {
			if (fresh) running.again = true;
			return running.done;
		}
		const request = { done: Promise.resolve(), again: false };
		const current = () => this.#running.get(key) === request && vrchatAuth.ownerUserId === owner;
		this.#running.set(key, request);
		request.done = Promise.resolve().then(async () => {
			try {
				while (current()) {
					request.again = false;
					await work(owner, () => current() && !request.again);
					if (!request.again) break;
				}
			} finally {
				if (this.#running.get(key) === request) this.#running.delete(key);
			}
		});
		return request.done;
	}

	/** Follows the account's friends topic: its snapshot and deltas are the list from then on. */
	#followFriends(owner: string) {
		const topic = friendsTopic(owner);
		this.#topic = topic;
		topic.listen((friends, status) => {
			if (this.#topic !== topic) return;
			if (status === 'live' && friends) {
				this.#stopWaiting();
				this.friends = friends;
				this.friendsLoaded = true;
				this.error = '';
				this.#friendsReady.resolve();
			} else if (status === 'closed') {
				// The server refused the subscription (it has no such account): no list will come.
				this.#stopWaiting();
				this.#friendsReady.resolve();
			} else {
				// Nothing else reads the list, so a socket that does not deliver it is said, not hidden,
				// also over a list it delivered before. Each failed retry is part of the same wait.
				this.#topicWait ??= setTimeout(() => {
					if (this.#topic === topic) this.error = m.sidebar_friends_waiting_for_live();
				}, FRIENDS_TOPIC_WAIT_MS);
			}
		});
	}

	#stopWaiting() {
		clearTimeout(this.#topicWait);
		this.#topicWait = undefined;
	}

	loadFavorites(fresh = false): Promise<void> {
		return this.#once('favorites', fresh, async (_owner, current) => {
			const groups = await loadFriendGroups().catch(() => undefined);
			if (groups && current()) this.groups = groups;
		});
	}

	loadMe(fresh = false): Promise<void> {
		return this.#once('me', fresh, async (owner, current) => {
			const version = this.#profileVersion;
			const me = await api.get<Me>(accountPath(owner, '/me')).catch(() => null);
			if (!me || !current()) return;
			// An edit saved meanwhile has the newer profile, but its answer does not say where the
			// account is, so that much of the read still counts.
			this.me = version === this.#profileVersion ? me : this.me && { ...this.me, currentLocation: me.currentLocation };
			this.currentLocation = me.currentLocation ?? null;
		});
	}

	/** Follows the account's current instance topic: the game's instance and its players are read from it. */
	#followInstance(owner: string) {
		const topic = currentInstanceTopic(owner);
		this.#instanceTopic = topic;
		topic.listen((state) => {
			if (this.#instanceTopic !== topic) return;
			this.gameInstance = state ? gameInstanceOf(state, owner) : { location: null, playerIds: new Set() };
		});
	}

	/**
	 * The original's friendsInSameInstance location: a friend whose location VRChat hides but who is in
	 * the game's instance by the game log counts as being there (upstream PR 1138).
	 */
	sameInstanceLocation(friend: { userId: string; location?: string | null }): string {
		const location = friend.location ?? '';
		if (!isRealInstance(location) && this.gameInstance.location && this.gameInstance.playerIds.has(friend.userId)) return this.gameInstance.location;
		return location;
	}

	loadGroupInstances(fresh = false): Promise<void> {
		return this.#once('groups', fresh, async (owner, current) => {
			const list = await api.get<GroupInstance[]>(accountPath(owner, '/group-instances')).catch(() => undefined);
			if (list && current()) this.groupInstances = list;
		});
	}

	/** The refresh button: read the friend list from VRChat again, then reload. */
	async refresh() {
		const account = vrchatAuth.ownerUserId;
		if (!account || this.refreshing) return;
		this.start();
		const session = this.#session;
		const current = () => session === this.#session && account === vrchatAuth.ownerUserId;
		this.refreshing = true;
		try {
			// A refresh VRChat refused is said, and what the server holds is still reloaded.
			await api.post(accountPath(account, '/friends/refresh'), {}).catch((err) => {
				if (current()) toastError(err);
			});
			if (!current()) return;
			// What the refresh changed about the friends comes as the topic's deltas. What its events
			// asked for is read right here, not once more when their wait is over.
			this.#reloadFavorites.cancel();
			this.#reloadMe.cancel();
			await Promise.all([this.loadFavorites(true), this.loadMe(true)]);
		} finally {
			if (session === this.#session) this.refreshing = false;
		}
	}

	async saveMe(changes: { status?: string; statusDescription?: string }) {
		await this.#editProfile('/me', changes);
	}

	/** The original's own-profile toggles: Avatar Cloning, Booping, Show Mutual Friends, Show Discord Connections, Display Age Verification. */
	async saveOptions(changes: { allowAvatarCopying?: boolean; isBoopingEnabled?: boolean; hasSharedConnectionsOptOut?: boolean; hasDiscordFriendsOptOut?: boolean; ageVerificationStatus?: '18+' | 'hidden' }) {
		await this.#editProfile('/me/options', changes);
	}

	async #editProfile(path: string, changes: object) {
		const account = vrchatAuth.ownerUserId;
		if (!account) return;
		this.start();
		const session = this.#session;
		const edit = ++this.#edit;
		const me = await api.put<Me>(accountPath(account, path), changes);
		if (session !== this.#session || account !== vrchatAuth.ownerUserId || edit < this.#profileVersion) return;
		this.#profileVersion = edit;
		this.me = { ...me, currentLocation: me.currentLocation ?? this.me?.currentLocation };
	}
}

export const sidebarData = new SidebarData();
