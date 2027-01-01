import { isRealInstance } from '#lib/instances/location.js';

export type Friend = { userId: string; displayName: string; state: string; location?: string | null; thumbnailImageUrl?: string | null };

// A shared private or traveling label tells us nothing about who is together.
export function inviteFriends(friends: Friend[], location: string | null, favorites: ReadonlySet<string>) {
	const here = isRealInstance(location);
	const inInstance: Friend[] = [];
	const vip: Friend[] = [];
	const others: Friend[] = [];
	const active: Friend[] = [];
	const onlineIds = new Set<string>();
	for (const friend of friends) {
		if (friend.state === 'online') {
			onlineIds.add(friend.userId);
			if (here && friend.location === location) inInstance.push(friend);
			else if (favorites.has(friend.userId)) vip.push(friend);
			else others.push(friend);
		} else if (friend.state === 'active') active.push(friend);
	}
	return { inInstance, vip, others, active, onlineIds };
}

export function addRecipients(selected: string[], added: string[]) {
	return [...new Set([...selected, ...added])];
}
