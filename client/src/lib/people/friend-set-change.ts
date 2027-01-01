/**
 * Whether the friend list gained or lost someone, which is what the original's friendship event
 * said and what the Friend List page's details (bio, note, memo, time together, mutuals) must be
 * read again for. A friend's presence or status changing is not one: the page's rows do not follow
 * the friends topic, only the set of rows does. `before` is undefined until the topic has delivered
 * its first list, which is a start and not a change.
 */
export function friendSetChanged(before: readonly { userId: string }[] | undefined, after: readonly { userId: string }[]): boolean {
	if (!before) return false;
	if (before.length !== after.length) return true;
	const ids = new Set(before.map((friend) => friend.userId));
	return after.some((friend) => !ids.has(friend.userId));
}
