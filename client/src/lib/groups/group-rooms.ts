import type { Friend } from '#lib/api/types.js';
import type { GameInstance } from '#lib/live/topics/current-instance.js';

// The order of a group's instances, as the original's applyGroupDialogInstances sorts them: the one
// you are in first, then by who is in it (friends, and you), then by player count. The original
// leaves ties to the order VRChat listed them in, which differs from one read to the next; here
// they go by location (upstream issue 1419).

export type GroupRoom = { location: string; memberCount?: number };

export function sortGroupRooms<T extends GroupRoom>(rooms: readonly T[], friendLocations: readonly (string | null | undefined)[], ownLocation: string): T[] {
	const people = new Map<string, number>();
	for (const location of [...friendLocations, ownLocation]) if (location) people.set(location, (people.get(location) ?? 0) + 1);
	const own = (room: T) => (ownLocation && room.location === ownLocation ? 1 : 0);
	return [...rooms].sort(
		(a, b) =>
			own(b) - own(a) ||
			(people.get(b.location) ?? 0) - (people.get(a.location) ?? 0) ||
			(b.memberCount ?? 0) - (a.memberCount ?? 0) ||
			a.location.localeCompare(b.location)
	);
}

/**
 * The rooms of a group's Instances tab (upstream issue 569), as the original's applyGroupDialogInstances
 * builds them: besides the rooms VRChat lists, any of this group's instances a friend is in and the
 * account's own, in the order `sortGroupRooms` gives.
 */
export function groupRoomsFor<T extends GroupRoom>(groupId: string, listed: readonly T[], friendLocations: readonly (string | null | undefined)[], ownLocation: string): T[] {
	const tag = `~group(${groupId})`;
	const known = new Set(listed.map((room) => room.location));
	const extra = [...friendLocations, ownLocation].filter((location): location is string => !!location && location.includes(tag) && !known.has(location));
	return sortGroupRooms([...listed, ...[...new Set(extra)].map((location) => ({ location }) as T)], friendLocations, ownLocation);
}

/** The original's applyGroupDialogInstances trusts the game roster over stale presence
 * in the current room. Friends still traveling to a room remain visible there. */
export function groupRoomRosters<T extends GroupRoom, F extends Pick<Friend, 'userId' | 'location' | 'travelingToLocation'>>(
	groupId: string, listed: readonly T[], friends: readonly F[], ownLocation: string, game: GameInstance
) {
	const current = game.location === ownLocation && ownLocation.includes(`~group(${groupId})`) ? game.friendIds : undefined;
	const byRoom = new Map<string, F[]>();
	const locations: string[] = [];
	for (const friend of friends) {
		const traveling = friend.location === 'traveling';
		let location = traveling ? friend.travelingToLocation : friend.location;
		if (current?.has(friend.userId)) location = ownLocation;
		else if (current && location === ownLocation && !traveling) continue;
		if (!location) continue;
		locations.push(location);
		const roster = byRoom.get(location) ?? [];
		roster.push(friend);
		byRoom.set(location, roster);
	}
	return groupRoomsFor(groupId, listed, locations, ownLocation).map((room) => {
		const friends = byRoom.get(room.location) ?? [];
		return { room, friends, friendIds: new Set(friends.map((friend) => friend.userId)) };
	});
}
