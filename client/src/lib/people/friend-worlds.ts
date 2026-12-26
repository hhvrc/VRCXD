import type { Friend } from '#lib/api/types.js';
import { parseLocation } from '#lib/instances/location.js';

/** The length of the current visible stay, excluding stale locations during travel. */
export function stayDuration(friend: Friend, now: number, showAgeGated: boolean): number | null {
	if (friend.state !== 'online' || friend.pendingOffline || !friend.locationSince) return null;
	const location = parseLocation(friend.location ?? '');
	if (!location.isRealInstance || (location.ageGate && !showAgeGated)) return null;
	const since = Date.parse(friend.locationSince);
	return Number.isFinite(since) && since <= now ? now - since : null;
}

export type WorldInstance = { instanceId: string; members: Friend[] };
export type WorldGroup = { worldId: string; count: number; instances: WorldInstance[] };

/**
 * The Friends Locations worlds view, which the original does not have: online friends by world,
 * then by instance within the world. A friend with no instance to show (private, traveling,
 * offline, or not online at all) is left out. The world with the most friends comes first, and the
 * fullest instance first within a world; equal counts fall back to the id, so the blocks do not
 * swap places when the friend list is merely resorted.
 */
export function worldGroups(friends: Friend[], locationOf: (friend: Friend) => string): WorldGroup[] {
	const worlds = new Map<string, Map<string, Friend[]>>();
	for (const friend of friends) {
		if (friend.state !== 'online') continue;
		const L = parseLocation(locationOf(friend));
		if (!L.isRealInstance || !L.worldId || !L.instanceId) continue;
		// The tag without a short name, so one instance is not split by how each friend's tag was written.
		const instanceId = `${L.worldId}:${L.instanceId}`;
		let instances = worlds.get(L.worldId);
		if (!instances) worlds.set(L.worldId, (instances = new Map()));
		const members = instances.get(instanceId);
		if (members) members.push(friend);
		else instances.set(instanceId, [friend]);
	}
	const byId = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);
	return [...worlds.entries()]
		.map(([worldId, found]) => {
			const instances = [...found.entries()]
				.map(([instanceId, members]) => ({ instanceId, members }))
				.sort((a, b) => b.members.length - a.members.length || byId(a.instanceId, b.instanceId));
			return { worldId, count: instances.reduce((sum, instance) => sum + instance.members.length, 0), instances };
		})
		.sort((a, b) => b.count - a.count || byId(a.worldId, b.worldId));
}
