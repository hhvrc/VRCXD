import { mergeTags, parseTags, tagKey } from '#lib/favorites/custom-tags.js';
import { describe, expect, test } from 'vitest';
import {
	byPlayers,
	cardPadding,
	compareCards,
	defaultSelection,
	favoriteGrid,
	favoriteWindow,
	historyCards,
	localCard,
	remainingSelection,
	searchCards,
	selectionExists,
	toCard,
	type Card,
	type Favorite,
	type LocalFavorite,
	type Slot
} from '../people/favorite-cards.js';

const fav = (targetId: string, targetName: string, fields: Partial<Favorite> = {}): Favorite => ({ id: `fvrt_${targetId}`, type: 'world', targetId, targetName, groupName: 'worlds1', ...fields }) as Favorite;
const local = (targetId: string, targetName: string, fields: Partial<LocalFavorite> = {}): LocalFavorite => ({ groupName: 'Mine', targetId, targetName, ...fields });
const card = (id: string, name: string, createdAt?: string): Card => ({ id, name, favorite: createdAt ? fav(id, name, { createdAt }) : undefined });
const slot = (name: string, count: number): Slot => ({ type: 'world', name, displayName: name, capacity: 100, count, visibility: 'private' });
const byName = compareCards({ sortPlayers: false, sortByDate: false, occupants: {} });

describe('favorite card sort', () => {
	test('by name, ignoring case', () => {
		expect([card('b', 'beta'), card('a', 'Alpha')].sort(byName).map((c) => c.id)).toEqual(['a', 'b']);
	});

	test('by date, newest favorite first', () => {
		const byDate = compareCards({ sortPlayers: false, sortByDate: true, occupants: {} });
		expect([card('old', 'a', '2026-01-01'), card('new', 'b', '2026-06-01')].sort(byDate).map((c) => c.id)).toEqual(['new', 'old']);
	});

	test('date uses VRChat page order, with pending additions newest first', () => {
		const byDate = compareCards({ sortPlayers: false, sortByDate: true, occupants: {} });
		const rows = [fav('later', 'A', { sortOrder: 50, createdAt: '2026-03-01' }), fav('first', 'B', { sortOrder: 0, createdAt: '2026-01-01' }),
			fav('pending', 'C', { sortOrder: null, createdAt: '2026-04-01' }), fav('new', 'D', { createdAt: '2026-05-01' })];
		expect(rows.map(toCard).sort(byDate).map((c) => c.id)).toEqual(['new', 'pending', 'first', 'later']);
	});

	test('by players, worlds with no count last (upstream issue 674)', () => {
		const occupants = { wrld_a: 3, wrld_b: 10 };
		const cards = [card('wrld_none', 'x'), card('wrld_a', 'y'), card('wrld_b', 'z')];
		expect(cards.sort(compareCards({ sortPlayers: true, sortByDate: true, occupants })).map((c) => c.id)).toEqual(['wrld_b', 'wrld_a', 'wrld_none']);
		expect(byPlayers(occupants)(card('wrld_a', ''), card('wrld_b', ''))).toBeGreaterThan(0);
	});
});

describe('favorite cards', () => {
	test('a VRChat favorite shows its own name and thumbnail', () => {
		expect(toCard(fav('wrld_1', 'Home', { thumbnailImageUrl: 'thumb' }))).toMatchObject({ id: 'wrld_1', name: 'Home', image: 'thumb' });
	});

	test('a local favorite that is also a VRChat one uses that favorite', () => {
		const remote = fav('wrld_1', 'Home');
		expect(localCard(local('wrld_1', 'Home'), 'world', [remote], [])).toMatchObject({ localGroups: ['Mine'], favorite: remote });
	});

	test('a local friend shows the sidebar name, status and picture', () => {
		const friends = [{ userId: 'usr_a', displayName: 'Alice Now', status: 'active', thumbnailImageUrl: 'pic', location: 'wrld_1:1' }];
		const shown = localCard(local('usr_a', 'Alice Then'), 'friend', [], friends);
		expect(shown).toMatchObject({ name: 'Alice Now', image: 'pic', favorite: { status: 'active', location: 'wrld_1:1', missing: false } });
	});

	test('only a local favorite never stored (its name is its id) is unavailable', () => {
		expect(localCard(local('wrld_1', 'wrld_1'), 'world', [], []).favorite?.missing).toBe(true);
		expect(localCard(local('wrld_2', 'Somewhere'), 'world', [], []).favorite?.missing).toBe(false);
	});

	test('avatar history cards carry their VRChat favorite when there is one', () => {
		const remote = fav('avtr_1', 'Robot');
		const cards = historyCards(
			[
				{ id: 'avtr_1', name: 'Robot', lastUsedAt: '', isCurrent: true },
				{ id: 'avtr_2', name: 'Cat', authorName: 'Bob', lastUsedAt: '', isCurrent: false }
			],
			[remote]
		);
		expect(cards[0].favorite).toBe(remote);
		expect(cards[1].favorite).toMatchObject({ targetId: 'avtr_2', targetName: 'Cat', authorName: 'Bob' });
	});
});

// The original searches the local groups and VRChat's alike (upstream issue 735 for author tags).
describe('favorite search', () => {
	const lists = {
		localFavorites: [local('wrld_1', 'Sunset Bar', { authorName: 'Ann', tags: ['author_tag_chill'] })],
		favorites: [fav('wrld_1', 'Sunset Bar'), fav('wrld_2', 'Night Club', { authorName: 'Sunny' })],
		friends: []
	};

	test('by name or author, each world once, the local one first', () => {
		const found = searchCards('  SUN ', 'name', 'world', lists, byName);
		expect(found.map((c) => [c.id, c.localGroups])).toEqual([
			['wrld_1', ['Mine']],
			['wrld_2', undefined]
		]);
	});

	test('local and remote friend usernames are searchable after three characters', () => {
		const friends = {
			localFavorites: [local('usr_1', 'Jane', { username: 'Alice1' })],
			favorites: [fav('usr_2', 'Bob', { username: 'Alice2' })],
			friends: []
		};
		expect(searchCards(' AL ', 'name', 'friend', friends, byName)).toEqual([]);
		expect(searchCards('LIc', 'name', 'friend', friends, byName).map((x) => x.id)).toEqual(['usr_1', 'usr_2']);
	});

	test('worlds by author tag', () => {
		expect(searchCards('chill', 'tag', 'world', lists, byName).map((c) => c.id)).toEqual(['wrld_1']);
		expect(searchCards('sunset', 'tag', 'world', lists, byName)).toEqual([]);
	});

	test('the tag mode is only for worlds', () => {
		expect(searchCards('ann', 'tag', 'avatar', lists, byName).map((c) => c.id)).toEqual(['wrld_1']);
	});
});

// Searching avatar favorites froze the page when an avatar was in several groups, as it was
// listed once for each.
describe('upstream #1067 #986 searching avatar favorites lists an avatar once', () => {
	test('an avatar favorited in two groups and kept locally is one result', () => {
		const avatar = (id: string, name: string, groupName: string) => fav(id, name, { type: 'avatar', groupName });
		const lists = {
			localFavorites: [local('avtr_1', 'Fox Avatar'), { ...local('avtr_1', 'Fox Avatar'), groupName: 'Other' }],
			favorites: [avatar('avtr_1', 'Fox Avatar', 'avatars1'), avatar('avtr_1', 'Fox Avatar', 'avatars2'), avatar('avtr_2', 'Fox Kit', 'avatars1')],
			friends: []
		};
		expect(searchCards('fox', 'name', 'avatar', lists, byName)[0].localGroups).toEqual(['Mine', 'Other']);
		expect(searchCards('fox', 'name', 'avatar', lists, byName).map((c) => c.id)).toEqual(['avtr_1', 'avtr_2']);
	});
});

test('a reload drops stale selections and retains every remaining choice', () => {
	expect(remainingSelection(['a', 'b', 'c'], [card('d', ''), card('c', ''), card('b', '')])).toEqual(['b', 'c']);
});

describe('the group that opens', () => {
	test('the first VRChat group with anything in it, else the first', () => {
		expect(defaultSelection('world', [slot('worlds1', 0), slot('worlds2', 3)], [], 0)).toEqual({ kind: 'remote', key: 'worlds2' });
		expect(defaultSelection('world', [slot('worlds1', 0)], [], 0)).toEqual({ kind: 'remote', key: 'worlds1' });
	});

	test('then the first local group, then Local History for avatars', () => {
		expect(defaultSelection('world', [], [{ name: 'Mine', count: 1 }], 0)).toEqual({ kind: 'local', key: 'Mine' });
		expect(defaultSelection('avatar', [], [], 2)).toEqual({ kind: 'history', key: 'local-history' });
		expect(defaultSelection('world', [], [], 2)).toBeNull();
	});

	test('a chosen group is kept while it still exists', () => {
		const slots = [slot('worlds1', 1)];
		const locals = [{ name: 'Mine', count: 1 }];
		expect(selectionExists({ kind: 'remote', key: 'worlds1' }, 'world', slots, locals)).toBe(true);
		expect(selectionExists({ kind: 'remote', key: 'gone' }, 'world', slots, locals)).toBe(false);
		expect(selectionExists({ kind: 'local', key: 'Mine' }, 'world', slots, locals)).toBe(true);
		expect(selectionExists({ kind: 'history', key: 'local-history' }, 'avatar', slots, locals)).toBe(true);
		expect(selectionExists({ kind: 'history', key: 'local-history' }, 'world', slots, locals)).toBe(false);
		expect(selectionExists(null, 'world', slots, locals)).toBe(false);
	});
});

// The original's useFavoritesCardScaling.
describe('favorite card grid', () => {
	test('as many 260px columns as fit, stretched once the row is full', () => {
		expect(favoriteGrid(1100, 1, 1, 10, 'avatar').style).toBe('grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 12px;');
	});

	test('fewer cards than fit keep their width', () => {
		expect(favoriteGrid(1100, 1, 1, 2, 'avatar').style).toBe('grid-template-columns: repeat(2, 260px); gap: 12px;');
	});

	test('before the width is known there is one column', () => {
		expect(favoriteGrid(0, 1, 1, 5, 'avatar').style).toBe('grid-template-columns: repeat(1, minmax(0, 1fr)); gap: 12px;');
	});

	test('upstream #510 #1477 scale and spacing size the cards, gaps and padding', () => {
		expect(favoriteGrid(1100, 1.5, 2, 1, 'avatar').style).toBe('grid-template-columns: repeat(1, 390px); gap: 32px;');
		expect(cardPadding(1, 1)).toBe('padding: 8px 10px; gap: 10px;');
		expect(cardPadding(0.1, 0.1)).toBe('padding: 4px 4px; gap: 4px;');
	});
});

// Thousands of locally saved worlds could not be narrowed by the tags VRChat shows on them.
describe('upstream #1275 searching local world favorites by tag', () => {
	test('finds the saved worlds whose author tags match, whatever their names', () => {
		const lists = {
			localFavorites: [local('wrld_1', 'Alpha', { tags: ['author_tag_horror', 'system_approved'] }), local('wrld_2', 'Horror Hall', { tags: ['author_tag_chill'] })],
			favorites: [],
			friends: []
		};
		expect(searchCards('HORR', 'tag', 'world', lists, byName).map((c) => c.id)).toEqual(['wrld_1']);
		expect(searchCards('approved', 'tag', 'world', lists, byName)).toEqual([]);
	});
});

describe('the virtual favorites grid', () => {
	test.each(['avatar', 'world', 'friend'] as const)('%s mounts nearby rows and reaches a partial final row', (kind) => {
		const grid = favoriteGrid(1100, 1, 1, 10001, kind);
		expect(grid.columns).toBe(4);
		expect(grid.rowHeight).toBe(kind === 'friend' ? 58 : 66);
		expect(grid.height).toBe(2501 * grid.stride - 12);
		const middle = favoriteWindow(grid, 1000 * grid.stride + 1, 600);
		expect(middle.start).toBe(995 * 4);
		expect(middle.top).toBe(995 * grid.stride);
		expect(middle.end - middle.start).toBeLessThan(100);
		const bottom = favoriteWindow(grid, grid.height, 600);
		expect(bottom.end).toBe(10001);
		expect(bottom.top + Math.ceil((bottom.end - bottom.start) / 4) * grid.stride - 12).toBe(grid.height);
	});

	test('resize, small scales and filtering clamp a stale scroll offset', () => {
		const grid = favoriteGrid(480, 0.6, 0.5, 1000, 'friend');
		expect(grid.columns).toBe(3);
		expect(grid.rowHeight).toBe(42);
		expect(favoriteWindow(favoriteGrid(480, 0.6, 0.5, 2, 'friend'), 8000, 600)).toEqual({ start: 0, end: 2, top: 0 });
		expect(favoriteGrid(480, 1, 1, 0, 'world').height).toBe(0);
	});
});

test('upstream #1165 tags keep their spelling and are scoped to one account and collection', () => {
	expect(parseTags(' #Co-op, co-op , VR, , #')).toEqual(['Co-op', 'VR']);
	expect(tagKey('usr_one', 'friend')).not.toBe(tagKey('usr_two', 'friend'));
	expect(tagKey('usr_one', 'world')).not.toBe(tagKey('usr_one', 'avatar'));
});

for (const kind of ['friend', 'world', 'avatar'] as const) {
	test(`upstream #1165 search custom ${kind} tags across groups and show each favorite once`, () => {
		const lists = {
			localFavorites: [local('a', 'First'), local('a', 'First', { groupName: 'Other' })],
			favorites: [fav('a', 'First'), fav('b', 'Second'), fav('c', 'Unrelated')],
			friends: [],
			customTags: new Map([['a', ['VR', 'Dance']], ['b', ['dance']]])
		};
		expect(searchCards('#vr', 'name', kind, lists, byName).map((card) => card.localGroups)).toEqual([['Mine', 'Other']]);
		expect(searchCards('DANCE', 'name', kind, lists, byName).map((card) => card.id)).toEqual(['a', 'b']);
		expect(searchCards('#First', 'name', kind, lists, byName)).toEqual([]);
		expect(searchCards('#', 'name', kind, lists, byName)).toEqual([]);
	});
}

test('upstream #1165 a late snapshot keeps edits, removals and other browser labels', () => {
	const local = new Map([['a', ['Local', 'VR']], ['b', ['Offline']]]);
	const stored = { a: ['vr', 'Remote'], c: ['Old'], d: ['Removed'], e: ['Other'] };
	const edits = new Map([['c', ['New']], ['d', []]]);
	expect(Object.fromEntries(mergeTags(local, stored, edits))).toEqual({
		a: ['vr', 'Remote', 'Local'], b: ['Offline'], c: ['New'], e: ['Other']
	});
});
