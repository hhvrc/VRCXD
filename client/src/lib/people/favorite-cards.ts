import { isFavoriteSearch } from '#lib/favorites/custom-tags.js';
import type { Favorites } from '#lib/api/types.js';

// The cards of the original's FavoritesFriend, FavoritesWorld and FavoritesAvatar pages, without
// the page: what a VRChat favorite, a local one and an avatar history entry show as, the sort and
// the search over them, which group opens first, and the card grid's sizing
// (useFavoritesCardScaling).

export type FavoriteKind = 'friend' | 'world' | 'avatar';

export type Favorite = Favorites['favorites'][number] & {
	createdAt?: string | null;
	sortOrder?: number | null;
	username?: string | null;
	authorId?: string | null;
	authorName?: string | null;
	releaseStatus?: string | null;
	tags?: string[] | null;
	status?: string | null;
	statusDescription?: string | null;
	state?: string | null;
	location?: string | null;
	travelingToLocation?: string | null;
	missing?: boolean;
};
export type Slot = { type: string; name: string; displayName: string; capacity: number; count: number; visibility: string };
export type LocalGroup = { name: string; count: number };
export type LocalFavorite = { username?: string | null; groupName: string; targetId: string; targetName: string; thumbnailImageUrl?: string | null; authorName?: string | null; authorId?: string | null; releaseStatus?: string | null; tags?: string[] | null };
export type HistoryEntry = { id: string; name: string; authorId?: string | null; authorName?: string | null; thumbnailImageUrl?: string | null; lastUsedAt: string; isCurrent: boolean };
export type Card = { id: string; name: string; image?: string | null; favorite?: Favorite; localGroups?: string[]; history?: HistoryEntry };
export type Selection = { kind: 'remote' | 'local' | 'history'; key: string };

/** The sidebar's view of a friend, as much of it as a local friend favorite shows. */
export type FriendSummary = {
	userId: string;
	displayName?: string | null;
	thumbnailImageUrl?: string | null;
	status?: string | null;
	statusDescription?: string | null;
	state?: string | null;
	location?: string | null;
	travelingToLocation?: string | null;
};

export type CardSort = { sortPlayers: boolean; sortByDate: boolean; occupants: Record<string, number> };

/** The world Players sort: most players first, worlds with no count last (upstream issue 674). */
export function byPlayers(occupants: Record<string, number>) {
	return (a: Card, b: Card) => (occupants[b.id] ?? -1) - (occupants[a.id] ?? -1);
}

/** Players when asked for, else newest favorite first when sorting by date, else by name. */
export function compareCards(sort: CardSort) {
	const players = byPlayers(sort.occupants);
	return (a: Card, b: Card): number => {
		if (sort.sortPlayers) return players(a, b);
		if (sort.sortByDate) {
			// As in compareByFavoriteSortOrder, new rows missing from the last sync come first.
			const order = (a.favorite?.sortOrder ?? -1) - (b.favorite?.sortOrder ?? -1);
			return order || (b.favorite?.createdAt ?? '').localeCompare(a.favorite?.createdAt ?? '');
		}
		return a.name.toLowerCase().localeCompare(b.name.toLowerCase());
	};
}

export const toCard = (f: Favorite): Card => ({ id: f.targetId, name: f.targetName, image: f.thumbnailImageUrl, favorite: f });

/**
 * A local favorite as a card. Like the original, it shows what is known of the world, avatar or
 * friend: the stored author and release status, or the friend's live status from the sidebar. Only
 * one the server never stored (its name is the id) counts as unavailable.
 */
export function localCard(f: LocalFavorite, type: FavoriteKind, favorites: Favorite[], friends: FriendSummary[]): Card {
	const remote = favorites.find((x) => x.targetId === f.targetId);
	if (remote) return { id: f.targetId, name: f.targetName, image: f.thumbnailImageUrl, localGroups: [f.groupName], favorite: remote };
	const friend = type === 'friend' ? friends.find((x) => x.userId === f.targetId) : undefined;
	const favorite: Favorite = {
		id: `local:${f.targetId}`,
		type,
		targetId: f.targetId,
		targetName: f.targetName,
		thumbnailImageUrl: f.thumbnailImageUrl ?? friend?.thumbnailImageUrl ?? undefined,
		authorId: f.authorId,
		authorName: f.authorName,
		releaseStatus: f.releaseStatus,
		tags: f.tags,
		status: friend?.status,
		statusDescription: friend?.statusDescription,
		state: friend?.state,
		location: friend?.location,
		travelingToLocation: friend?.travelingToLocation,
		missing: f.targetName === f.targetId
	};
	return { id: f.targetId, name: friend?.displayName ?? f.targetName, image: favorite.thumbnailImageUrl, localGroups: [f.groupName], favorite };
}

/** Local Avatar History as cards, each with its VRChat favorite when there is one. */
export function historyCards(history: HistoryEntry[], favorites: Favorite[]): Card[] {
	return history.map((h): Card => ({ id: h.id, name: h.name, image: h.thumbnailImageUrl, history: h, favorite: favorites.find((x) => x.targetId === h.id) ?? ({ targetId: h.id, targetName: h.name, authorName: h.authorName } as Favorite) }));
}

/**
 * The search over the local groups and VRChat's alike, by name or author, or for worlds by author
 * tag (upstream issue 735). Each target once, the local one first.
 */
export function searchCards(
	term: string,
	mode: 'name' | 'tag',
	type: FavoriteKind,
	lists: { localFavorites: LocalFavorite[]; favorites: Favorite[]; friends: FriendSummary[]; customTags?: Map<string, string[]> },
	compare: (a: Card, b: Card) => number
): Card[] {
	if (!isFavoriteSearch(term)) return [];
	const text = term.trim().toLowerCase();
	const tagOnly = text.startsWith('#');
	const needle = tagOnly ? text.slice(1).trim() : text;
	const matches = ({ targetId, targetName, authorName, tags, username }: Favorite | LocalFavorite) => {
		if (lists.customTags?.get(targetId)?.some((tag) => tag.toLowerCase().includes(needle))) return true;
		if (tagOnly) return false;
		return type === 'world' && mode === 'tag'
			? (tags ?? []).some((tag) => tag.startsWith('author_tag_') && tag.substring(11).toLowerCase().includes(needle))
			: targetName.toLowerCase().includes(needle) || ((type === 'friend' ? username : authorName) ?? '').toLowerCase().includes(needle);
	};
	// Search results collapse duplicate local copies. Keep their groups so Delete
	// can ask which one to remove, independently of the selected sidebar group.
	const local = new Map<string, Card>();
	for (const f of lists.localFavorites) {
		if (!matches(f)) continue;
		const existing = local.get(f.targetId);
		if (existing) existing.localGroups?.push(f.groupName);
		else local.set(f.targetId, localCard(f, type, lists.favorites, lists.friends));
	}
	const remote = new Map<string, Card>();
	for (const f of lists.favorites) {
		if (local.has(f.targetId) || remote.has(f.targetId)) continue;
		if (matches(f)) {
			remote.set(f.targetId, toCard(f));
		}
	}
	// FavoritesWorld and FavoritesAvatar append the sorted VRChat list after local matches.
	return [...local.values(), ...[...remote.values()].sort(compare)];
}

/** As in syncFavoriteSelection, only keep IDs still present in the chosen group. */
export function remainingSelection(chosen: string[], cards: Card[]): string[] {
	const present = new Set(cards.map((card) => card.id));
	return chosen.filter((id) => present.has(id));
}

/** Whether the chosen group is still there after a load. */
export function selectionExists(selected: Selection | null, type: FavoriteKind, slots: Slot[], localGroups: LocalGroup[]): boolean {
	if (!selected) return false;
	if (selected.kind === 'history') return type === 'avatar';
	if (selected.kind === 'remote') return slots.some((s) => s.name === selected.key);
	return localGroups.some((g) => g.name === selected.key);
}

/**
 * The group that opens first, as the original's selectDefaultGroup: the first VRChat group with
 * anything in it (or the first), then the first local group, then Local History.
 */
export function defaultSelection(type: FavoriteKind, slots: Slot[], localGroups: LocalGroup[], historyCount: number): Selection | null {
	const first = slots.find((g) => g.count > 0) ?? slots[0];
	if (first) return { kind: 'remote', key: first.name };
	if (localGroups[0]) return { kind: 'local', key: localGroups[0].name };
	if (type === 'avatar' && historyCount) return { kind: 'history', key: 'local-history' };
	return null;
}

/**
 * The original's useFavoritesCardScaling: as many columns of the scaled card width as fit, stretched
 * to fill the row only once there are enough cards to fill it; padding and gaps follow the scale.
 */
export function favoriteGrid(gridWidth: number, scale: number, spacing: number, count: number, type: FavoriteKind) {
	const minWidth = 260 * scale;
	const gap = Math.max(4, (12 + (scale - 1) * 8) * spacing);
	const maxColumns = gridWidth > 0 ? Math.max(1, Math.floor((gridWidth + gap) / (minWidth + gap)) || 1) : 1;
	const columns = Math.max(1, Math.min(count || 1, maxColumns));
	const track = count >= maxColumns ? 'minmax(0, 1fr)' : `${Math.round(minWidth)}px`;
	const style = `grid-template-columns: repeat(${columns}, ${track}); gap: ${Math.round(gap)}px;`;
	// The image normally sets the height. At small scales keep room for the
	// action button and the two lines of text even when the subtitle is empty.
	const image = (type === 'friend' ? 40 : 48) * scale;
	const rowHeight = Math.ceil(Math.max(image, 32, 13 * scale * 1.5 + 16)) + 2 * verticalPadding(scale, spacing) + 2;
	const stride = rowHeight + Math.round(gap);
	const rows = Math.ceil(count / columns);
	return { style, count, columns, rowHeight, stride, height: rows ? rows * stride - Math.round(gap) : 0 };
}

// As on My Avatars, mount five extra rows on either side of the viewport.
export function favoriteWindow(grid: ReturnType<typeof favoriteGrid>, scrollTop: number, viewport: number) {
	const { columns, count, stride, height } = grid;
	const top = Math.max(0, Math.min(scrollTop, height - viewport));
	const first = Math.max(0, Math.floor(top / stride) - 5);
	const end = Math.ceil((top + viewport) / stride) + 5;
	return { start: first * columns, end: Math.min(count, end * columns), top: first * stride };
}

function verticalPadding(scale: number, spacing: number) {
	return Math.round(Math.max(4, 8 * scale * spacing));
}

export function cardPadding(scale: number, spacing: number): string {
	return `padding: ${verticalPadding(scale, spacing)}px ${Math.round(Math.max(4, 10 * scale * spacing))}px; gap: ${Math.round(Math.max(4, 10 * scale * spacing))}px;`;
}
