// The original's shared/utils/groupOrder.js and the in-game sort of UserDialogGroupsTab: VRChat
// keeps your group order in its registry as VRC_GROUP_ORDER_<user id>, a JSON list of group ids.

export const groupOrderKey = (userId: string): string => `VRC_GROUP_ORDER_${userId}`;

/** The registry value as a list; Unity's strings may end with a NUL. Anything else is no order. */
export function parseGroupOrder(raw: unknown): string[] {
	if (typeof raw !== 'string' || !raw) return [];
	try {
		const parsed: unknown = JSON.parse(raw.replace(/\0+$/, ''));
		return Array.isArray(parsed) ? parsed.filter((id): id is string => typeof id === 'string') : [];
	} catch {
		return [];
	}
}

/** normalizeGroupOrder: the saved ids still valid, in their order, then the groups it lacks. */
export function normalizeGroupOrder(order: string[], groupIds: string[]): string[] {
	const valid = new Set(groupIds);
	const seen = new Set<string>();
	const out: string[] = [];
	for (const id of [...order.filter((id) => valid.has(id)), ...groupIds]) {
		if (!seen.has(id)) {
			seen.add(id);
			out.push(id);
		}
	}
	return out;
}

/** moveGroupInOrder: moves in place; false when the move does nothing or is out of range. */
export function moveGroupInOrder(order: string[], groupId: string, toIndex: number): boolean {
	const from = order.indexOf(groupId);
	if (from === -1 || toIndex < 0 || toIndex >= order.length || from === toIndex) return false;
	order.splice(toIndex, 0, ...order.splice(from, 1));
	return true;
}

/** sortGroupsByInGame: ordered ones first in their order, the rest after as they were. */
export function compareInGame(order: string[], a: string, b: string): number {
	const x = order.indexOf(a);
	const y = order.indexOf(b);
	if (x === -1 && y === -1) return 0;
	if (x === -1) return 1;
	if (y === -1) return -1;
	return x - y;
}

// Upstream #1976 (issues #1969 and #1310): the Groups tab's Visibility sort, its Group by
// visibility sections, and the search and sort in edit mode.

export type GroupVisibility = 'visible' | 'friends' | 'hidden';
type VisibilityOf = { name?: string; myMember?: { visibility?: string | null } | null; memberVisibility?: string | null };

const visibilityRank: Record<string, number> = { visible: 0, friends: 1, hidden: 2 };

/** The original's group visibility: myMember first, as memberVisibility goes stale after an edit. */
export function groupVisibility(g: VisibilityOf): string {
	return g.myMember?.visibility || g.memberVisibility || 'visible';
}

/** compareByGroupVisibility: Everyone, then Friends, then Hidden, each by name. */
export function compareByGroupVisibility(a: VisibilityOf, b: VisibilityOf): number {
	const rank = (g: VisibilityOf) => visibilityRank[groupVisibility(g)] ?? 0;
	const byName = typeof a.name === 'string' && typeof b.name === 'string' ? a.name.localeCompare(b.name) : 0;
	return rank(a) - rank(b) || byName;
}

/** The sections Group by visibility splits your groups into, empty ones left out, each in the order given. */
export function visibilitySections<T>(items: T[], visibilityOf: (item: T) => VisibilityOf): { visibility: GroupVisibility; items: T[] }[] {
	return (['visible', 'friends', 'hidden'] as const)
		.map((visibility) => ({ visibility, items: items.filter((item) => groupVisibility(visibilityOf(item)) === visibility) }))
		.filter((section) => section.items.length > 0);
}

/** In-Game Order and Visibility are your own groups' only; another user's page falls back to Alphabetical. */
export const selfOnlyGroupSort = (sort: string): boolean => sort === 'inGame' || sort === 'visibility';
export function groupSortFor(sort: string, isSelf: boolean): string {
	return !isSelf && selfOnlyGroupSort(sort) ? 'alphabetical' : sort;
}

/** The move arrows change the in-game order, so they show only while the list is in that order and whole. */
export const canMoveGroups = (sort: string, search: string): boolean => sort === 'inGame' && !search.trim();

/** Reset Order saves the shown order as the in-game order: only for another sort, over every group. */
export const canResetGroupOrder = (sort: string, search: string): boolean => sort !== 'inGame' && !search.trim();
