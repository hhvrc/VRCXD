export type SpeechWatch = { userId: string; kind: string };

export function replaceWatches(watches: SpeechWatch[], kind: string, ids: string[]): SpeechWatch[] {
	const others = watches.filter((w) => w.kind !== kind);
	const next = [...others, ...Array.from(new Set(ids), (userId) => ({ userId, kind }))];
	return next.length <= 64 ? next : watches;
}

export function watchOptions(friends: { userId: string; displayName: string | null }[], watches: SpeechWatch[], missing: string) {
	const people = new Map(friends.map((f) => [f.userId, f.displayName || f.userId]));
	// A former friend must still be removable, even while the roster is refreshing.
	for (const w of watches) if (!people.has(w.userId)) people.set(w.userId, missing + ' ' + w.userId.slice(-6));
	return Array.from(people, ([value, label]) => ({ value, label })).sort((a, b) => a.label.localeCompare(b.label));
}
