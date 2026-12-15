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
