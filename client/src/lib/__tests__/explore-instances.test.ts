import { describe, expect, test } from 'vitest';
import {
	MAX_USER_ICONS,
	applyPage,
	contentQuery,
	eventTimeGroups,
	exploreCard,
	friendNamesByLocation,
	isInstanceShelf,
	pickActiveShelf,
	replaceEvent,
	shapeShelves,
	shelfTitle,
	type DiscoverShelf,
	type ExploreInstance,
	type ShelfEntry
} from '../instances/explore-instances.js';

// The original's Explore Instances page (upstream 0ab47294): useExploreInstances, ExploreInstanceCard
// and ExploreEvents, without their requests.

const shelf = (id: string, over: Partial<DiscoverShelf> & { kind?: string; pageSize?: number; title?: string } = {}): DiscoverShelf => ({
	id,
	type: 'ContentShelf',
	isEnabled: true,
	priority: 0,
	data: { title: over.title ?? id, contentSource: { kind: over.kind ?? 'instanceDiscover', pagination: over.pageSize ? { pageSize: over.pageSize } : undefined } },
	...over
});
const entry = (id: string, over: Parameters<typeof shelf>[1] = {}, state: Partial<ShelfEntry> = {}): ShelfEntry => ({ ...shapeShelves([shelf(id, over)])[0], ...state });
const instance = (over: Partial<ExploreInstance> = {}): ExploreInstance => ({ id: 'wrld_1:1', location: 'wrld_1:1', ...over });

describe('the shelves', () => {
	test('only enabled content shelves are kept, lowest priority first, with nothing loaded', () => {
		const shelves = shapeShelves([
			shelf('ip_late', { priority: 30 }),
			shelf('ip_banner', { type: 'QuickMenuBanner' }),
			shelf('ip_off', { isEnabled: false }),
			shelf('ip_first', { priority: 5 }),
			shelf('ip_events', { priority: 10, kind: 'calendarDiscover' })
		]);

		expect(shelves.map((s) => s.shelf.id)).toEqual(['ip_first', 'ip_events', 'ip_late']);
		expect(shelves[0]).toMatchObject({ items: [], nextCursor: null, isLoading: false, hasLoaded: false, error: false });
	});

	test('no answer is no shelves', () => {
		expect(shapeShelves(null)).toEqual([]);
		expect(shapeShelves(undefined)).toEqual([]);
	});

	test('a shelf of instances is a tab and any other kind is an events button', () => {
		expect(isInstanceShelf(entry('ip_a'))).toBe(true);
		expect(isInstanceShelf(entry('ip_b', { kind: 'calendarDiscover' }))).toBe(false);
		expect(isInstanceShelf(entry('ip_c', { data: null }))).toBe(false);
	});

	test("an event shelf's title loses the padding VRChat sends", () => {
		expect(shelfTitle(entry('ip_a', { title: '  Events ' }))).toBe('Events');
		expect(shelfTitle(entry('ip_b', { data: null }))).toBe('');
	});

	test('the page lands on the first tab, not on an events shelf listed before it', () => {
		const shelves = [entry('ip_events', { kind: 'calendarDiscover' }), entry('ip_popular'), entry('ip_new')];
		expect(pickActiveShelf(shelves, '')).toBe('ip_popular');
	});

	test('the open shelf stays open while it is still listed, and gives way when it is gone', () => {
		const shelves = [entry('ip_popular'), entry('ip_events', { kind: 'calendarDiscover' })];
		expect(pickActiveShelf(shelves, 'ip_events')).toBe('ip_events');
		expect(pickActiveShelf(shelves, 'ip_removed')).toBe('ip_popular');
	});

	test('with no tab the first shelf opens, and with no shelf none', () => {
		expect(pickActiveShelf([entry('ip_events', { kind: 'calendarDiscover' })], '')).toBe('ip_events');
		expect(pickActiveShelf([], 'ip_old')).toBe('');
	});
});

describe('paging a shelf', () => {
	test('a first load or a refresh sends no page size and no cursor, even with a cursor in hand', () => {
		expect(contentQuery(entry('ip_a', { pageSize: 12 }, { nextCursor: 'cursor_5' }), false)).toEqual({});
	});

	test("Load more sends the shelf's page size and the cursor the last page gave", () => {
		expect(contentQuery(entry('ip_a', { pageSize: 12 }, { nextCursor: 'cursor_5' }), true)).toEqual({ n: 12, nextCursor: 'cursor_5' });
	});

	test('Load more on a shelf with no page size leaves the size to the default', () => {
		expect(contentQuery(entry('ip_a', {}, { nextCursor: 'cursor_5' }), true)).toEqual({ nextCursor: 'cursor_5' });
	});

	test('Load more adds to what is shown and takes the new cursor', () => {
		const shown = entry('ip_a', {}, { items: [instance({ id: 'a' })], nextCursor: 'cursor_1' });
		const next = applyPage(shown, { results: [instance({ id: 'b' })], nextCursor: 'cursor_2' }, true);
		expect(next.items.map((i) => i.id)).toEqual(['a', 'b']);
		expect(next.nextCursor).toBe('cursor_2');
	});

	test('a refresh replaces what is shown', () => {
		const shown = entry('ip_a', {}, { items: [instance({ id: 'a' }), instance({ id: 'b' })], nextCursor: 'cursor_2' });
		const next = applyPage(shown, { results: [instance({ id: 'c' })], nextCursor: 'cursor_1' }, false);
		expect(next.items.map((i) => i.id)).toEqual(['c']);
		expect(next.nextCursor).toBe('cursor_1');
	});

	test('the last page has no cursor, so Load more goes away', () => {
		const shown = entry('ip_a', {}, { items: [instance({ id: 'a' })], nextCursor: 'cursor_1' });
		expect(applyPage(shown, { results: [instance({ id: 'b' })] }, true).nextCursor).toBeNull();
		expect(applyPage(shown, null, true)).toEqual({ items: shown.items, nextCursor: null });
		expect(applyPage(shown, {}, false)).toEqual({ items: [], nextCursor: null });
	});
});

describe('the names in a shelf', () => {
	// VRChat swaps punctuation for look-alikes, which the cards showed as they came.
	test('instance and world names are put back, in an instance shelf only', () => {
		const page = { results: [instance({ displayName: 'Chill＃1', description: 'a⁄b', world: { name: 'Bar＠night', description: 'ǃ' } })] };
		expect(applyPage(entry('ip_a'), page, false).items[0]).toMatchObject({ displayName: 'Chill#1', description: 'a/b', world: { name: 'Bar@night', description: '!' } });
		expect(applyPage(entry('ip_e', { kind: 'calendar' }), page, false).items[0]).toMatchObject({ displayName: 'Chill＃1' });
	});
});

describe('friends present', () => {
	test('friends are listed under the instance they are in, by display name', () => {
		const names = friendNamesByLocation([
			{ userId: 'usr_a', displayName: 'Alice', location: 'wrld_1:1~region(eu)' },
			{ userId: 'usr_b', displayName: 'Bob', location: 'wrld_1:1~region(eu)' },
			{ userId: 'usr_c', displayName: 'Carol', location: 'wrld_2:9' }
		]);
		expect(names.get('wrld_1:1~region(eu)')).toEqual(['Alice', 'Bob']);
		expect(names.get('wrld_2:9')).toEqual(['Carol']);
		expect(names.get('wrld_1:2')).toBeUndefined();
	});

	test('offline, private and traveling friends are in no instance', () => {
		const names = friendNamesByLocation([
			{ userId: 'usr_a', displayName: 'Alice', location: 'offline' },
			{ userId: 'usr_b', displayName: 'Bob', location: 'private' },
			{ userId: 'usr_c', displayName: 'Carol', location: 'traveling' },
			{ userId: 'usr_d', displayName: 'Dan', location: '' },
			{ userId: 'usr_e', displayName: 'Eve' }
		]);
		expect(names.size).toBe(0);
	});

	test('a friend with no name yet is listed by id', () => {
		expect(friendNamesByLocation([{ userId: 'usr_a', displayName: '', location: 'wrld_1:1' }]).get('wrld_1:1')).toEqual(['usr_a']);
	});
});

describe('an instance card', () => {
	const catalog = {
		categories: [
			{ id: 'icat_music', name: 'Music', iconUrl: 'vrchat://category_music_shows' },
			{ id: 'icat_odd', name: 'Odd', iconUrl: 'vrchat://category_unheard_of' }
		],
		vibes: [
			{ id: 'ivib_chill', title: 'Chill' },
			{ id: 'ivib_loud', title: 'Loud' }
		]
	};
	const none = { categories: [], vibes: [] };

	test('the region and the access type come from the location tag', () => {
		const card = exploreCard(instance({ location: 'wrld_1:1~group(grp_1)~groupAccessType(public)~region(jp)' }), [], none);
		expect(card).toMatchObject({ region: 'jp', regionTitle: 'Japan', accessTypeLabel: 'Group Public' });
		expect(exploreCard(instance({ location: 'wrld_1:1~hidden(usr_1)' }), [], none)).toMatchObject({ region: 'us', regionTitle: 'US West', accessTypeLabel: 'Friends+' });
	});

	test('the owner opens a group, a user, or nothing', () => {
		expect(exploreCard(instance({ ownerId: 'grp_1' }), [], none).ownerKind).toBe('group');
		expect(exploreCard(instance({ ownerId: 'usr_1' }), [], none).ownerKind).toBe('user');
		expect(exploreCard(instance({ ownerId: null }), [], none).ownerKind).toBeNull();
		expect(exploreCard(instance(), [], none).ownerKind).toBeNull();
	});

	test('the friend count is the friends known to be there, or what VRChat lists when that is more', () => {
		expect(exploreCard(instance({ friendOccupants: [{}] }), ['Alice', 'Bob'], none).friendCount).toBe(2);
		expect(exploreCard(instance({ friendOccupants: [{}, {}, {}] }), ['Alice'], none).friendCount).toBe(3);
		expect(exploreCard(instance(), [], none).friendCount).toBe(0);
	});

	test('the category has its name and icon, the fallback icon when its picture is unknown, and is absent when unlisted', () => {
		expect(exploreCard(instance({ categoryId: 'icat_music' }), [], catalog).category).toEqual({ name: 'Music', icon: 'ri-music-2-line' });
		expect(exploreCard(instance({ categoryId: 'icat_odd' }), [], catalog).category).toEqual({ name: 'Odd', icon: 'ri-apps-2-line' });
		expect(exploreCard(instance({ categoryId: 'icat_gone' }), [], catalog).category).toBeNull();
		expect(exploreCard(instance(), [], catalog).category).toBeNull();
	});

	test('vibes are named in order, and an unknown one is left out', () => {
		expect(exploreCard(instance({ vibeIds: ['ivib_loud', 'ivib_gone', 'ivib_chill'] }), [], catalog).vibes).toEqual(['Loud', 'Chill']);
		expect(exploreCard(instance(), [], catalog).vibes).toEqual([]);
	});

	test('the row shows the first pictures and counts the users it has none for', () => {
		const icons = Array.from({ length: 12 }, (_, i) => `https://example.invalid/${i}.png`);
		const card = exploreCard(instance({ userIcons: [...icons.slice(0, 3), null, '', ...icons.slice(3)], userCount: 30 }), [], none);
		expect(card.visibleIcons).toEqual(icons);
		expect(card.userIcons).toEqual(icons.slice(0, MAX_USER_ICONS));
		expect(card.hiddenUserCount).toBe(30 - MAX_USER_ICONS);
	});

	test('nobody is hidden when every user has a picture in the row', () => {
		const card = exploreCard(instance({ userIcons: ['https://example.invalid/a.png', 'https://example.invalid/b.png'], userCount: 2 }), [], none);
		expect(card.hiddenUserCount).toBe(0);
		expect(exploreCard(instance(), [], none)).toMatchObject({ userIcons: [], visibleIcons: [], hiddenUserCount: 0 });
	});
});

describe('a shelf of events', () => {
	const event = (id: string, startsAt: string) => ({ id, startsAt });

	test('events starting together share a heading, and headings run earliest first', () => {
		const groups = eventTimeGroups(
			[event('late', '2026-12-02T20:00:00.000Z'), event('a', '2026-12-01T18:00:00.000Z'), event('b', '2026-12-01T18:00:00.000Z')],
			(startsAt) => `at ${startsAt}`
		);
		expect(groups.map((g) => [g.key, g.label, g.events.map((e) => e.id)])).toEqual([
			['2026-12-01T18:00:00.000Z', 'at 2026-12-01T18:00:00.000Z', ['a', 'b']],
			['2026-12-02T20:00:00.000Z', 'at 2026-12-02T20:00:00.000Z', ['late']]
		]);
	});

	test('no events are no headings', () => {
		expect(eventTimeGroups([], () => '')).toEqual([]);
	});

	test('a followed event replaces its own row and keeps what the answer left out', () => {
		const items = [
			{ id: 'cal_1', ownerId: 'grp_1', ownerName: 'Group', userInterest: { isFollowing: false } },
			{ id: 'cal_2', ownerId: 'grp_1', userInterest: { isFollowing: false } }
		] as never[];
		const next = replaceEvent(items, { id: 'cal_1', userInterest: { isFollowing: true } } as never);
		expect(next).toEqual([
			{ id: 'cal_1', ownerId: 'grp_1', ownerName: 'Group', userInterest: { isFollowing: true } },
			{ id: 'cal_2', ownerId: 'grp_1', userInterest: { isFollowing: false } }
		]);
	});

	test("a field the answer leaves empty keeps the shelf's value", () => {
		const items = [{ id: 'cal_1', ownerIconUrl: 'https://example.invalid/icon.png', title: 'Meetup', userInterest: { isFollowing: false } }] as never[];
		const next = replaceEvent(items, { id: 'cal_1', ownerIconUrl: null, title: undefined, userInterest: { isFollowing: true } } as never);
		expect(next).toEqual([{ id: 'cal_1', ownerIconUrl: 'https://example.invalid/icon.png', title: 'Meetup', userInterest: { isFollowing: true } }]);
	});

	test('an event that is not listed changes nothing', () => {
		const items = [{ id: 'cal_1' }] as never[];
		expect(replaceEvent(items, { id: 'cal_other' })).toEqual(items);
	});
});
