import { timestampDate, type Timestamp } from '@bufbuild/protobuf/wkt';
import type {
	CurrentInstance as CurrentInstanceMessage,
	CurrentInstancePlayer as CurrentInstancePlayerMessage,
	TopicDelta,
	TopicSnapshot
} from '#lib/gen/vrcx_live_pb.js';
import type { TopicCodec } from '#lib/api/topics.svelte.js';

// The "current_instance" topic's payloads as the player list the app shows (GET player-list's
// shape): the instance the account's game is in, its world and one row per player, which the
// original keeps as currentInstanceWorld and currentInstanceUsersData. The account moving to
// another instance, or leaving the game, is a delta like any other. Pure: current-instance.svelte.ts
// is the store around it.

export const CURRENT_INSTANCE_TOPIC = 'current_instance';

export type CurrentInstancePlayer = {
	userId: string;
	displayName: string;
	joinedAt: string;
	trustLevel: string;
	tags: string[];
	developerType: string;
	status: string;
	statusDescription: string | null;
	thumbnailImageUrl: string | null;
	bioLinks: string[];
	note: string | null;
	memo: string | null;
	platform: string | null;
	isFriend: boolean;
	isBlocked: boolean;
	isMuted: boolean;
	isAvatarInteractionDisabled: boolean;
	ageVerified: boolean;
	sharedGroups: { id: string; name: string }[];
};

export type CurrentInstanceWorld = {
	id: string;
	name: string;
	description: string | null;
	authorId: string | null;
	authorName: string | null;
	imageUrl: string | null;
	thumbnailImageUrl: string | null;
	releaseStatus: string | null;
	tags: string[];
	platforms: string[];
	capacity: number | null;
	recommendedCapacity: number | null;
	createdAt: string | null;
	updatedAt: string | null;
	isHome: boolean;
};

/** Where the account is and who is there; a null location and no players when it is in no instance. */
export type CurrentInstance = {
	location: string | null;
	joinedAt: string | null;
	world: CurrentInstanceWorld | null;
	/** A connected PC reports its game running and this is its open stay (the players include the account itself); false for VRChat's own location. */
	pcGame: boolean;
	players: CurrentInstancePlayer[];
};

/** What is shown before the topic has delivered, and for an account that is in no instance. */
export const NO_INSTANCE: CurrentInstance = { location: null, joinedAt: null, world: null, pcGame: false, players: [] };

const text = (value: string) => (value === '' ? null : value);
const time = (value: Timestamp | undefined) => (value ? timestampDate(value).toISOString() : null);

/** One row as GET player-list returns it: what the server leaves empty is null here too. */
export function playerFromEntry(p: CurrentInstancePlayerMessage): CurrentInstancePlayer {
	return {
		userId: p.userId,
		displayName: p.displayName,
		joinedAt: time(p.joinedAt) ?? '',
		trustLevel: p.trustLevel,
		tags: [...p.tags],
		developerType: p.developerType,
		status: p.status,
		statusDescription: text(p.statusDescription),
		thumbnailImageUrl: text(p.thumbnailImageUrl),
		bioLinks: [...p.bioLinks],
		note: text(p.note),
		memo: text(p.memo),
		platform: text(p.platform),
		isFriend: p.isFriend,
		isBlocked: p.isBlocked,
		isMuted: p.isMuted,
		isAvatarInteractionDisabled: p.isAvatarInteractionDisabled,
		ageVerified: p.ageVerified,
		sharedGroups: p.sharedGroups.map(({ id, name }) => ({ id, name }))
	};
}

/** The instance and its world, without the players. */
function instanceFromMessage(i: CurrentInstanceMessage | undefined): Omit<CurrentInstance, 'players'> {
	const w = i?.world;
	return {
		location: text(i?.location ?? ''),
		joinedAt: time(i?.joinedAt),
		pcGame: i?.pcGame ?? false,
		world: w
			? {
					id: w.id,
					name: w.name,
					description: text(w.description),
					authorId: text(w.authorId),
					authorName: text(w.authorName),
					imageUrl: text(w.imageUrl),
					thumbnailImageUrl: text(w.thumbnailImageUrl),
					releaseStatus: text(w.releaseStatus),
					tags: [...w.tags],
					platforms: [...w.platforms],
					capacity: w.capacity ?? null,
					recommendedCapacity: w.recommendedCapacity ?? null,
					createdAt: time(w.createdAt),
					updatedAt: time(w.updatedAt),
					isHome: w.isHome
				}
			: null
	};
}

/** In the order they joined, then by id: the order GET player-list lists them in. */
function joinedFirst(a: CurrentInstancePlayer, b: CurrentInstancePlayer): number {
	const byTime = (Date.parse(a.joinedAt) || 0) - (Date.parse(b.joinedAt) || 0);
	return byTime !== 0 ? byTime : a.userId < b.userId ? -1 : a.userId > b.userId ? 1 : 0;
}

/** The snapshot as the whole state, the players in the order the server sends them. */
export function applyCurrentInstanceSnapshot(payload: TopicSnapshot['payload']): CurrentInstance | undefined {
	if (payload.case !== 'currentInstance') return undefined;
	return { ...instanceFromMessage(payload.value.instance), players: payload.value.players.map(playerFromEntry) };
}

/**
 * The state after a delta: an instance in it replaces the instance (another one, none, or the same
 * with its world changed), upserts replace a player's row or add it, removals drop it, and the
 * players stay in joined order. A new object whenever anything changed, the same one otherwise.
 */
export function applyCurrentInstanceDelta(state: CurrentInstance, payload: TopicDelta['payload']): CurrentInstance | undefined {
	if (payload.case !== 'currentInstance') return undefined;
	const { instance, upserts, removedUserIds } = payload.value;
	if (!instance && !upserts.length && !removedUserIds.length) return state;
	let players = state.players;
	if (upserts.length || removedUserIds.length) {
		const byId = new Map(players.map((p) => [p.userId, p]));
		for (const id of removedUserIds) byId.delete(id);
		for (const entry of upserts) byId.set(entry.userId, playerFromEntry(entry));
		players = [...byId.values()].sort(joinedFirst);
	}
	const { location, joinedAt, world, pcGame } = instance ? instanceFromMessage(instance) : state;
	return { location, joinedAt, world, pcGame, players };
}

export const currentInstanceCodec: TopicCodec<CurrentInstance> = { snapshot: applyCurrentInstanceSnapshot, delta: applyCurrentInstanceDelta };

/** The game's own instance by the PC's game log and who is in it besides the account: what GET game/instance answered. */
export type GameInstance = { location: string | null; playerIds: Set<string>; friendIds?: Set<string> };

/**
 * The sidebar's "Same Instance" input, from the topic. Only a stay a PC game keeps open counts: with
 * no PC game the location is VRChat's own (and the list the account alone), which GET game/instance
 * answered with no location. The topic's players include the account itself, which the REST ids did
 * not, so it is dropped here.
 */
export function gameInstanceOf(state: CurrentInstance, owner: string): GameInstance {
	if (!state.pcGame || !state.location) return { location: null, playerIds: new Set() };
	const others = state.players.filter((p) => p.userId !== owner);
	// An empty snapshot cannot disprove presence. A roster with only the account can.
	return {
		location: state.location,
		playerIds: new Set(others.map((p) => p.userId)),
		friendIds: state.players.length ? new Set(others.filter((p) => p.isFriend).map((p) => p.userId)) : undefined
	};
}

/** Only known memberships are available. Forget the selected group when its last player leaves. */
export function playersByGroup(players: CurrentInstancePlayer[], selected: string) {
	const names = new Map<string, string>();
	for (const player of players) for (const group of player.sharedGroups) names.set(group.id, group.name || group.id);
	const groups = [...names].sort((a, b) => a[1].localeCompare(b[1]) || a[0].localeCompare(b[0]));
	const groupId = names.has(selected) ? selected : '';
	return { groups, groupId, rows: groupId ? players.filter((p) => p.sharedGroups.some((g) => g.id === groupId)) : players };
}
