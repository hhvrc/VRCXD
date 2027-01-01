// The order of a world's instances, as the original's applyWorldDialogInstances sorts them: the
// instance the dialog was opened from first (upstream issue 597), then the one the game is in, then
// by friends there (by player count when neither has friends), then by instance id so it stays stable.

export type WorldRoom = { location: string; occupants: number; friends: readonly unknown[] };

export function compareRooms(openedLocation: string | undefined, currentLocation: string | null | undefined): (a: WorldRoom, b: WorldRoom) => number {
	const rank = (room: WorldRoom) => (room.location === openedLocation ? 2 : room.location === currentLocation ? 1 : 0);
	return (a, b) => {
		if (rank(a) !== rank(b)) return rank(b) - rank(a);
		if (a.friends.length === 0 && b.friends.length === 0 && a.occupants !== b.occupants) return b.occupants - a.occupants;
		if (a.friends.length !== b.friends.length) return b.friends.length - a.friends.length;
		return a.location.localeCompare(b.location);
	};
}

export function sortRooms<T extends WorldRoom>(rooms: readonly T[], openedLocation: string | undefined, currentLocation: string | null | undefined): T[] {
	return [...rooms].sort(compareRooms(openedLocation, currentLocation));
}
