// The Feed's exclude filter: the original's feedTable.excludedUserIds and excludeFeedUser
// (legacy/src/stores/feed.js, upstream b948a39d). The users picked are left out of every feed
// type; the server does the leaving out (GET feed's exclude), so this only keeps the list.
//
// The list is kept as the original keeps it, under VRCX_feedTableExcludedUsers as an object of user
// id to display name, so a user who is no longer a friend still shows by name in the picker.

/** The most users the feed leaves out: the server reads no more (FeedService.MaxExcludedUsers). */
export const MAX_FEED_EXCLUDED_USERS = 500;

export const FEED_EXCLUDED_USERS_KEY = 'VRCX_feedTableExcludedUsers';

/** User id to the name last seen for them, in the order they were picked. */
export type ExcludedUsers = Map<string, string>;

/** What was stored: an object of id to name (the original's JSON string, or the object itself). Anything else reads as none. */
export function readExcludedUsers(stored: unknown): ExcludedUsers {
	let value = stored;
	if (typeof value === 'string') {
		try {
			value = JSON.parse(value);
		} catch {
			// Not JSON: nothing is excluded.
			value = null;
		}
	}
	const users: ExcludedUsers = new Map();
	if (!value || typeof value !== 'object' || Array.isArray(value)) return users;
	for (const [id, name] of Object.entries(value as Record<string, unknown>)) {
		if (users.size >= MAX_FEED_EXCLUDED_USERS) break;
		if (id.startsWith('usr_')) users.set(id, typeof name === 'string' && name ? name : id);
	}
	return users;
}

/** As it is stored: id to name. */
export function storedExcludedUsers(users: ExcludedUsers): Record<string, string> {
	return Object.fromEntries(users);
}

/**
 * The original's excludeFeedUser, the context menu's Hide from feed: the user is added with the
 * name the row showed. The same list comes back when they are already in it, or when it is full.
 */
export function excludeUser(users: ExcludedUsers, userId: string, displayName = ''): ExcludedUsers {
	if (!userId || users.has(userId) || users.size >= MAX_FEED_EXCLUDED_USERS) return users;
	return new Map(users).set(userId, displayName || userId);
}

/**
 * The picker's new selection: the ids picked, in the order given and at most the cap, each with
 * the friend's current name, or the name kept for them, or the id (the original's saveExcludedUsers).
 */
export function setExcludedUsers(users: ExcludedUsers, ids: string[], nameOf: (id: string) => string | undefined): ExcludedUsers {
	const next: ExcludedUsers = new Map();
	for (const id of ids) {
		if (next.size >= MAX_FEED_EXCLUDED_USERS) break;
		if (id && !next.has(id)) next.set(id, nameOf(id) || users.get(id) || id);
	}
	return next;
}

/** GET feed's exclude parameter. */
export function excludeParam(users: ExcludedUsers): string {
	return [...users.keys()].join(',');
}

type PickerFriend = { userId: string; displayName: string; state: string };
export type PickerOption = { value: string; label: string; separator?: boolean };

/**
 * The picker's rows, as the original's userPickerGroups: the excluded users first, then the friends
 * not excluded, online, then active, then offline, each section by name and below a line. The
 * original also lists favorites in a section of their own; the picker here has no section names,
 * so favorites are found under their state.
 */
export function excludePickerOptions(users: ExcludedUsers, friends: readonly PickerFriend[], nameOf: (id: string) => string | undefined): PickerOption[] {
	const options: PickerOption[] = [...users].map(([id, name]) => ({ value: id, label: nameOf(id) || name }));
	const byName = (a: PickerFriend, b: PickerFriend) => a.displayName.localeCompare(b.displayName);
	for (const state of ['online', 'active', 'offline']) {
		const section = friends.filter((f) => !users.has(f.userId) && (f.state === state || (state === 'offline' && f.state !== 'online' && f.state !== 'active'))).sort(byName);
		section.forEach((f, i) => options.push({ value: f.userId, label: f.displayName || f.userId, separator: i === 0 && options.length > 0 }));
	}
	return options;
}
