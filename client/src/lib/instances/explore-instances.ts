// The original's Explore Instances page without its requests (upstream 0ab47294,
// views/ExploreInstances): which of VRChat's discover shelves are tabs and in what order, what a
// page of a shelf adds and where the next one starts, which friends are in a listed instance, and
// what an instance card shows. The requests are explore-instances.svelte.ts's.
import type { LiveInstance } from '#lib/components/instance/instance-info.svelte';
import type { CalendarEvent } from '#lib/nav/tools.js';
import { INSTANCE_CATEGORY_ICONS, type InstanceCategory, type InstanceVibe } from './instance-create.js';
import { sanitizeEntity } from '../helpers/format.js';
import { translateAccessType } from './instance-name.js';
import { parseLocation, regionName, resolveRegion } from './location.js';

/** An item of GET infoPush with discover=true, as VRChat sends it. Only a ContentShelf is a shelf. */
export type DiscoverShelf = {
	id: string;
	type?: string;
	isEnabled?: boolean;
	priority?: number;
	data?: {
		title?: string | null;
		subtitle?: string | null;
		contentSource?: { kind?: string; pagination?: { pageSize?: number } | null } | null;
	} | null;
};

/** An instance in a shelf: VRChat's instance, with the world, owner and user pictures a card shows. */
export type ExploreInstance = LiveInstance & {
	id: string;
	location: string;
	world?: { name?: string | null; thumbnailImageUrl?: string | null; description?: string | null } | null;
	ownerName?: string | null;
	ownerIconUrl?: string | null;
	dominantLanguage?: string | null;
	userIcons?: (string | null)[] | null;
	friendOccupants?: unknown[] | null;
};

/** A calendar event in a shelf: the event the Tools calendar shows, with its group's name and icon. */
export type ExploreEvent = CalendarEvent & { ownerName?: string | null };

export type ShelfItem = ExploreInstance | ExploreEvent;

/** GET infoPush/{id}/content: a page of a shelf, with a cursor while there is more. */
export type ShelfPage = { results?: ShelfItem[] | null; nextCursor?: string | null };

/** A shelf and what has been loaded of it. */
export type ShelfEntry = {
	shelf: DiscoverShelf;
	items: ShelfItem[];
	nextCursor: string | null;
	isLoading: boolean;
	hasLoaded: boolean;
	error: boolean;
};

/** The original's loadShelves: the enabled content shelves, lowest priority number first, nothing loaded yet. */
export function shapeShelves(items: DiscoverShelf[] | null | undefined): ShelfEntry[] {
	return (items ?? [])
		.filter((item) => item.type === 'ContentShelf' && item.isEnabled)
		.sort((a, b) => (a.priority ?? 0) - (b.priority ?? 0))
		.map((shelf) => ({ shelf, items: [], nextCursor: null, isLoading: false, hasLoaded: false, error: false }));
}

/** The original's isInstanceShelf: a shelf of instances is a tab; any other kind holds calendar events and is a button. */
export function isInstanceShelf(entry: ShelfEntry): boolean {
	return entry.shelf.data?.contentSource?.kind === 'instanceDiscover';
}

/** The shelf the page lands on: the one already open when it is still listed, else the first tab, else the first shelf. */
export function pickActiveShelf(entries: ShelfEntry[], activeShelfId: string): string {
	if (entries.some((entry) => entry.shelf.id === activeShelfId)) return activeShelfId;
	return (entries.find(isInstanceShelf) ?? entries[0])?.shelf.id ?? '';
}

/** An event shelf's button text; VRChat pads these titles. */
export function shelfTitle(entry: ShelfEntry): string {
	return (entry.shelf.data?.title ?? '').trim();
}

/**
 * What a request for a shelf's content sends, as the original's loadShelfContent: a first load or
 * a refresh sends neither (VRChat is then asked for 5), and Load more sends the shelf's own page
 * size, when it has one, with the cursor the last page gave.
 */
export function contentQuery(entry: ShelfEntry, append: boolean): { n?: number; nextCursor?: string } {
	if (!append) return {};
	const query: { n?: number; nextCursor?: string } = {};
	const pageSize = entry.shelf.data?.contentSource?.pagination?.pageSize;
	if (pageSize) query.n = pageSize;
	if (entry.nextCursor) query.nextCursor = entry.nextCursor;
	return query;
}

/** A page's results after what is there (Load more) or in place of it (a first load or a refresh), and the next cursor. */
export function applyPage(entry: ShelfEntry, page: ShelfPage | null | undefined, append: boolean): Pick<ShelfEntry, 'items' | 'nextCursor'> {
	let results = page?.results ?? [];
	// The original's loadShelfContent puts back the punctuation VRChat swaps out in the names and descriptions.
	if (isInstanceShelf(entry)) results = (results as ExploreInstance[]).map(readableInstance);
	return { items: append ? [...entry.items, ...results] : results, nextCursor: page?.nextCursor ?? null };
}

function readableInstance(instance: ExploreInstance): ExploreInstance {
	const out = sanitizeEntity(instance, ['displayName', 'description']);
	if (out.world) out.world = sanitizeEntity(out.world, ['name', 'description']);
	return out;
}

/**
 * The original's updateEvent: a followed or unfollowed event is laid over its row; an event not in
 * the list changes nothing. The server answers with the event as its own model, which names every
 * field and leaves the ones VRChat did not send empty, so an empty field keeps what the shelf gave.
 */
export function replaceEvent(items: ShelfItem[], event: { id: string }): ShelfItem[] {
	const sent = Object.fromEntries(Object.entries(event).filter(([, value]) => value !== null && value !== undefined));
	return items.map((item) => (item.id === event.id ? ({ ...item, ...sent } as ShelfItem) : item));
}

/**
 * The original's friendNamesByLocation: the friends in each instance, by its location tag, from
 * the friend list the page already has. Friends who are offline, private or traveling are in none.
 */
export function friendNamesByLocation(friends: readonly { userId: string; displayName?: string | null; location?: string | null }[]): Map<string, string[]> {
	const map = new Map<string, string[]>();
	for (const friend of friends) {
		const location = friend.location;
		if (!location?.startsWith('wrld_')) continue;
		const names = map.get(location) ?? [];
		names.push(friend.displayName || friend.userId);
		map.set(location, names);
	}
	return map;
}

/** The user pictures a card shows in a row before "+n". */
export const MAX_USER_ICONS = 8;

export type ExploreCard = {
	region: string;
	regionTitle: string;
	accessTypeLabel: string;
	ownerKind: 'group' | 'user' | null;
	/** The friends known to be there, or the number VRChat lists when that is more. */
	friendCount: number;
	category: { name: string; icon: string } | null;
	vibes: string[];
	/** Every picture VRChat gave, for the popover. */
	visibleIcons: string[];
	/** The first few, for the row. */
	userIcons: string[];
	/** The users the row has no picture for. */
	hiddenUserCount: number;
};

/** The original's ExploreInstanceCard: what it works out from the instance, the friends there and VRChat's categories and vibes. */
export function exploreCard(instance: ExploreInstance, friendNames: readonly string[], catalog: { categories: readonly InstanceCategory[]; vibes: readonly InstanceVibe[] }): ExploreCard {
	const L = parseLocation(instance.location);
	const region = resolveRegion(L);
	const ownerId = instance.ownerId ?? '';
	const match = catalog.categories.find((item) => item.id === instance.categoryId);
	const vibeById = new Map(catalog.vibes.map((vibe) => [vibe.id, vibe.title]));
	const visibleIcons = (instance.userIcons ?? []).filter((icon): icon is string => !!icon);
	const userIcons = visibleIcons.slice(0, MAX_USER_ICONS);
	return {
		region,
		regionTitle: regionName(region),
		accessTypeLabel: translateAccessType(L.accessTypeName),
		ownerKind: ownerId.startsWith('grp_') ? 'group' : ownerId ? 'user' : null,
		friendCount: Math.max(friendNames.length, instance.friendOccupants?.length ?? 0),
		category: match ? { name: match.name, icon: (match.iconUrl && INSTANCE_CATEGORY_ICONS[match.iconUrl]) || 'ri-apps-2-line' } : null,
		vibes: (instance.vibeIds ?? []).map((id) => vibeById.get(id)).filter((title): title is string => !!title),
		visibleIcons,
		userIcons,
		hiddenUserCount: (instance.userCount ?? 0) - userIcons.length
	};
}

/**
 * The original's ExploreEvents: events that start at the same moment under one heading, earliest
 * first. The heading's text is the caller's, since it follows the date settings.
 */
export function eventTimeGroups<T extends { startsAt: string }>(events: readonly T[], labelOf: (startsAt: string) => string): { key: string; label: string; events: T[] }[] {
	const groups = new Map<string, { key: string; label: string; events: T[] }>();
	for (const event of events) {
		const key = event.startsAt;
		let group = groups.get(key);
		if (!group) groups.set(key, (group = { key, label: labelOf(key), events: [] }));
		group.events.push(event);
	}
	return [...groups.values()].sort((a, b) => Date.parse(a.key) - Date.parse(b.key));
}
