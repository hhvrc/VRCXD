import { beforeEach, describe, expect, test, vi } from 'vitest';

const get = vi.fn();
const post = vi.fn();
vi.mock('#lib/api/client.js', async () => ({
	api: { get: (...args: unknown[]) => get(...args), post: (...args: unknown[]) => post(...args) },
	accountPath: (await import('./helpers/mocks.js')).accountPath
}));

const { clearCopiedNote, memoHasNote, copyNotesToMemos, filterNotedUsers, loadNotedUsers, selectedShown } = await import('../people/user-notes.js');

const now = Date.parse('2026-06-30T00:00:00Z');
const rows = [
	{ userId: 'usr_a', displayName: 'Alice', note: 'from work', memo: 'Ally', isFriend: true, lastSeen: '2026-06-29T00:00:00Z' },
	{ userId: 'usr_b', displayName: 'Bea', note: 'met at the Bar', isFriend: false, lastSeen: '2026-01-01T00:00:00Z' },
	{ userId: 'usr_c', displayName: 'Cy', note: 'dj', isFriend: false, lastSeen: null }
];
const all = { search: '', excludeFriends: false, unseenDays: 0 };
const ids = (filter: Partial<typeof all>) => filterNotedUsers(rows, { ...all, ...filter }, now).map((row) => row.userId);

beforeEach(() => {
	get.mockReset();
	post.mockReset();
});

describe('user notes', () => {
	test('upstream #1225 clearing a copied note requires whole lines and sends the reviewed text', async () => {
		const row = { ...rows[0], note: 'one\r\ntwo', memo: 'kept\none\ntwo\nother' };
		expect(memoHasNote(row)).toBe(true);
		expect(memoHasNote({ ...row, memo: 'prefix one\ntwo' })).toBe(false);
		expect(memoHasNote({ ...row, note: ' ' })).toBe(false);
		post.mockResolvedValue(false);
		expect(await clearCopiedNote('usr_me', row)).toBe(false);
		expect(post).toHaveBeenCalledWith('/1/accounts/usr_me/user-notes/usr_a/clear-copied', { expectedNote: row.note });
	});

	test('upstream #1988 lists the noted users, friends or not, and searches name, note and memo', async () => {
		get.mockResolvedValue(rows);
		expect(await loadNotedUsers('usr_me')).toBe(rows);
		expect(get).toHaveBeenCalledWith('/1/accounts/usr_me/user-notes');
		expect(ids({})).toEqual(['usr_a', 'usr_b', 'usr_c']);
		expect(ids({ search: ' ali' })).toEqual(['usr_a']);
		expect(ids({ search: 'bar' })).toEqual(['usr_b']);
		expect(ids({ search: 'ally' })).toEqual(['usr_a']);
	});

	test('upstream #1225 narrows to strangers not seen lately and copies only the selected shown', async () => {
		expect(ids({ excludeFriends: true })).toEqual(['usr_b', 'usr_c']);
		expect(ids({ unseenDays: 90 })).toEqual(['usr_b', 'usr_c']);
		expect(ids({ unseenDays: 365 })).toEqual(['usr_c']);

		const shown = filterNotedUsers(rows, { ...all, excludeFriends: true }, now);
		expect(selectedShown(shown, new Set(['usr_a', 'usr_c']))).toEqual(['usr_c']);

		post.mockResolvedValue({ copied: 1, unchanged: 0, tooLong: [] });
		await copyNotesToMemos('usr_me', ['usr_c']);
		expect(post).toHaveBeenCalledWith('/1/accounts/usr_me/user-notes/copy-to-memos', { userIds: ['usr_c'] });
	});
});
