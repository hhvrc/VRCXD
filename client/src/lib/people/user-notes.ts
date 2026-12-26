import { accountPath, api } from '#lib/api/client.js';

// The account's VRChat notes as one list (upstream issue 1988), and keeping some of them as VRCX
// memos (upstream issue 1225). The original has no such page. Both read what the server stored, and
// the note on VRChat is left as it is until a separate, confirmed clear.

export type NotedUser = {
	userId: string;
	displayName: string;
	thumbnailImageUrl?: string | null;
	note: string;
	memo?: string | null;
	isFriend: boolean;
	lastSeen?: string | null;
};

export type MemoCopyResult = { copied: number; unchanged: number; tooLong: string[] };

export type NoteFilter = {
	search: string;
	excludeFriends: boolean;
	/** Only users not seen for this many days, or never; 0 is everyone. */
	unseenDays: number;
};

export const loadNotedUsers = (account: string) => api.get<NotedUser[]>(accountPath(account, '/user-notes'));

export const copyNotesToMemos = (account: string, userIds: string[]) =>
	api.post<MemoCopyResult>(accountPath(account, '/user-notes/copy-to-memos'), { userIds });

// As MemoStore.ContainsNote, a partial line doesn't count as a copy.
export function memoHasNote(row: NotedUser): boolean {
	const lines = (value: string) => `\n${value.replace(/\r\n?/g, '\n')}\n`;
	return !!row.note.trim() && !!row.memo && lines(row.memo).includes(lines(row.note));
}

export const clearCopiedNote = (account: string, row: NotedUser) =>
	api.post<boolean>(accountPath(account, `/user-notes/${encodeURIComponent(row.userId)}/clear-copied`), { expectedNote: row.note });

export function filterNotedUsers(rows: NotedUser[], filter: NoteFilter, now = Date.now()): NotedUser[] {
	const term = filter.search.trim().toLocaleLowerCase();
	const before = now - filter.unseenDays * 86_400_000;
	return rows.filter(
		(row) =>
			(!filter.excludeFriends || !row.isFriend) &&
			(!filter.unseenDays || !row.lastSeen || Date.parse(row.lastSeen) < before) &&
			(!term || [row.displayName, row.note, row.memo].some((text) => text?.toLocaleLowerCase().includes(term)))
	);
}

/** What an action on the selection applies to: a selected user a filter has since hidden is left out. */
export function selectedShown(shown: NotedUser[], selected: ReadonlySet<string>): string[] {
	return shown.filter((row) => selected.has(row.userId)).map((row) => row.userId);
}
