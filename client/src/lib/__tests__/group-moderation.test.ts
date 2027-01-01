import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';

const get = vi.hoisted(() => vi.fn());
const post = vi.hoisted(() => vi.fn());
const del = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/client.js', async (actual) => ({ ...(await actual<typeof import('#lib/api/client.js')>()), api: { get, post, put: vi.fn(), delete: del } }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));
const userDialog = vi.hoisted(() => ({ setLabel: vi.fn(), isOpen: false, openGroupModeration: vi.fn() }));
vi.mock('#lib/people/user-dialog.svelte.js', () => ({ userDialog }));
const toast = vi.hoisted(() => ({ success: vi.fn(), info: vi.fn(), error: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));

import {
	AUDIT_LOG_MAX_DAYS,
	auditLogActors,
	auditLogDateRange,
	auditLogHistoryRange,
	auditLogRangeText,
	auditLogTypeName,
	calendarDayOf,
	canViewGroupHistory,
	FILTER_EVERYONE,
	groupModeration as M,
	memberDisplayName,
	resolveRoleNames,
	showGroupMemberModeration,
	SORTING_OPTIONS,
	type ModMember,
	auditLogValue
} from '../groups/group-moderation.svelte.js';
import { selectedCsv } from '../helpers/csv.js';

const base = '/1/accounts/usr_me/groups/grp_1';
const member = (userId: string, displayName = userId): ModMember => ({ userId, user: { id: userId, displayName } });
const page = (prefix: string, count: number) => Array.from({ length: count }, (_, i) => member(`usr_${prefix}${i}`, `${prefix} ${i}`));
const ALICE = 'usr_11111111-2222-3333-4444-555555555555';
const BOB = 'usr_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee';

/** Answers api.get by path with a function of the query. */
function answer(routes: Record<string, (query: Record<string, unknown>) => unknown>) {
	get.mockImplementation(async (path: string, query: Record<string, unknown> = {}) => {
		const route = routes[path];
		if (!route) throw new Error(`unexpected GET ${path}`);
		return route(query);
	});
}

beforeEach(() => {
	get.mockReset();
	post.mockReset();
	del.mockReset();
	toast.error.mockReset();
	toast.info.mockReset();
	toast.success.mockReset();
	userDialog.isOpen = false;
	userDialog.openGroupModeration.mockReset();
	M.id = 'grp_1';
	M.visible = true;
	M.loading = false;
	M.activeTab = 'members';
	M.activeInviteTab = 'sent';
	M.inviteTabOnOpen = '';
	M.historyUserOnOpen = null;
	M.loadInvitesOnOpen = false;
	M.groupRef = { id: 'grp_1', name: '' };
	M.reset();
	M.clearSelection();
	M.memberSortOrder = SORTING_OPTIONS[0];
	M.memberFilter = FILTER_EVERYONE;
});

afterEach(() => {
	vi.useRealTimers();
});

describe('auditLogTypeName', () => {
	test('converts a dotted audit log type to title case', () => {
		expect(auditLogTypeName('group.member.ban')).toBe('Member Ban');
	});

	test('a single segment after the group prefix is one word', () => {
		expect(auditLogTypeName('group.update')).toBe('Update');
	});

	test('several segments become several words', () => {
		expect(auditLogTypeName('group.role.member.add')).toBe('Role Member Add');
	});

	test('an empty or missing type is an empty name', () => {
		expect(auditLogTypeName('')).toBe('');
		expect(auditLogTypeName(null as unknown as string)).toBe('');
		expect(auditLogTypeName(undefined as unknown as string)).toBe('');
	});
});

describe('resolveRoleNames', () => {
	const roles = [
		{ id: 'role_1', name: 'Admin' },
		{ id: 'role_2', name: 'Moderator' },
		{ id: 'role_3', name: 'Member' }
	];

	test('role ids become comma separated names', () => {
		expect(resolveRoleNames(['role_1', 'role_3'], roles)).toBe('Admin, Member');
	});

	test('no role ids is an empty string', () => {
		expect(resolveRoleNames([], roles)).toBe('');
	});

	test('unknown role ids are skipped', () => {
		expect(resolveRoleNames(['role_1', 'role_unknown'], roles)).toBe('Admin');
	});

	test('missing role ids are an empty string', () => {
		expect(resolveRoleNames(null, roles)).toBe('');
		expect(resolveRoleNames(undefined, roles)).toBe('');
	});

	test('missing roles are an empty string', () => {
		expect(resolveRoleNames(['role_1'], null)).toBe('');
	});

	test('one role is its name without a comma', () => {
		expect(resolveRoleNames(['role_2'], roles)).toBe('Moderator');
	});
});

describe('group moderation tables', () => {
	test('bans fill the table', async () => {
		answer({ [`${base}/bans`]: () => [member('usr_a'), member('usr_b')] });
		await M.getAllGroupBans();
		expect(M.bans.map((b) => b.userId)).toEqual(['usr_a', 'usr_b']);
		expect(M.loading).toBe(false);
	});

	test('upstream #866 bans page through 100 at a time until a short page', async () => {
		answer({ [`${base}/bans`]: (q) => (q.offset === 0 ? page('a', 100) : page('b', 3)) });
		await M.getAllGroupBans();
		expect(M.bans).toHaveLength(103);
		M.bansSearch = ' B 2 ';
		expect(M.shownBans.map((r) => r.userId)).toEqual(['usr_b2']);
		M.bansSearch = '';
		expect(get.mock.calls.map((c) => c[1].offset)).toEqual([0, 100]);
	});

	test('bans of a group the tool has since left are dropped', async () => {
		answer({
			[`${base}/bans`]: () => {
				M.id = 'grp_2';
				return [member('usr_a')];
			}
		});
		await M.getAllGroupBans('grp_1');
		expect(M.bans).toEqual([]);
	});

	test('a failed bans read leaves the table empty and says so', async () => {
		get.mockRejectedValue(new Error('down'));
		await M.getAllGroupBans();
		expect(M.bans).toEqual([]);
		expect(toast.error).toHaveBeenCalledWith('Failed to get group bans');
		expect(M.loading).toBe(false);
	});

	test('bans stop paging when the tool is closed', async () => {
		answer({
			[`${base}/bans`]: () => {
				M.visible = false;
				return page('a', 100);
			}
		});
		await M.getAllGroupBans();
		expect(get).toHaveBeenCalledTimes(1);
		expect(M.bans).toHaveLength(100);
	});

	test('logs fill the table once per entry', async () => {
		answer({
			[`${base}/audit-logs`]: (q) =>
				q.offset === 0 ? { results: [{ id: 'log_1' }, { id: 'log_2' }], hasNext: true } : { results: [{ id: 'log_2' }, { id: 'log_3' }], hasNext: false }
		});
		await M.getAllGroupLogs();
		expect(M.logs.map((l) => l.id)).toEqual(['log_1', 'log_2', 'log_3']);
	});

	test('upstream #1052 #1088 exports only the selected audit columns with quoted descriptions and data', async () => {
		answer({ [`${base}/audit-logs`]: () => ({ results: [{ id: 'log_1', description: 'Kick, test', data: { x: 1 } }], hasNext: false }) });
		await M.getAllGroupLogs();
		const options = ['id', 'description', 'data'].map((label) => ({ label }));
		expect(selectedCsv(M.logs, options, ['data', 'description'], auditLogValue)).toBe('description,data\n"Kick, test","{""x"":1}"');
	});

	test('upstream #885 logs ask for the chosen event types', async () => {
		answer({ [`${base}/audit-logs`]: () => ({ results: [], hasNext: false }) });
		M.selectedAuditLogTypes = ['group.member.ban', 'group.member.kick'];
		await M.getAllGroupLogs('grp_1');
		expect(get.mock.calls[0][1].eventTypes).toBe('group.member.ban,group.member.kick');
		M.selectedAuditLogTypes = [];
		await M.getAllGroupLogs('grp_1');
		expect(get.mock.calls[1][1].eventTypes).toBeUndefined();
	});

	test('invites, join requests and blocked requests load side by side', async () => {
		let pending = 0;
		let most = 0;
		const slow = (rows: ModMember[]) => async () => {
			pending++;
			most = Math.max(most, pending);
			await Promise.resolve();
			pending--;
			return rows;
		};
		answer({
			[`${base}/invites`]: slow([member('usr_invited')]),
			[`${base}/requests`]: (q) => slow([member(q.blocked ? 'usr_blocked' : 'usr_asking')])()
		});
		await M.getAllGroupInvitesAndJoinRequests();
		expect(most).toBe(3);
		expect(M.invites.map((r) => r.userId)).toEqual(['usr_invited']);
		expect(M.joinRequests.map((r) => r.userId)).toEqual(['usr_asking']);
		expect(M.blocked.map((r) => r.userId)).toEqual(['usr_blocked']);
	});
});

describe('group moderation selection', () => {
	// Group moderators needed to look up members by ID for bulk actions.
	test('upstream #773 every usr_ id in the input is selected', async () => {
		answer({ [`${base}/members/${ALICE}`]: () => member(ALICE, 'Alice'), [`${base}/members/${BOB}`]: () => member(BOB, 'Bob') });
		await M.selectUserIds(`${ALICE}, and ${BOB}`);
		expect([...M.selected.keys()].sort()).toEqual([ALICE, BOB].sort());
	});

	test('input without a usr_ id is looked up as it is', async () => {
		answer({ [`${base}/members/someone`]: () => member('usr_someone', 'Someone') });
		await M.selectUserIds('someone');
		expect([...M.selected.keys()]).toEqual(['usr_someone']);
	});

	test('empty input selects nobody', async () => {
		await M.selectUserIds('');
		expect(get).not.toHaveBeenCalled();
		expect(M.selected.size).toBe(0);
	});

	test('a member with a user object is selected as the group returned it', async () => {
		answer({ [`${base}/members/${ALICE}`]: () => ({ ...member(ALICE, 'Alice'), roleIds: ['role_1'] }) });
		await M.addToSelection(ALICE);
		expect(M.selected.get(ALICE)?.roleIds).toEqual(['role_1']);
		expect(get).toHaveBeenCalledTimes(1);
	});

	test('a member without a user object is completed from the user lookup', async () => {
		answer({
			[`${base}/members/${ALICE}`]: () => ({ userId: ALICE, roleIds: ['role_1'] }),
			[`/1/users/${ALICE}`]: () => ({ id: ALICE, displayName: 'Alice' })
		});
		await M.addToSelection(ALICE);
		expect(M.selected.get(ALICE)).toMatchObject({ userId: ALICE, roleIds: ['role_1'], user: { displayName: 'Alice' } });
	});

	test('reset clears every table and the member search', () => {
		M.members = [member('usr_a')];
		M.bans = [member('usr_b')];
		M.invites = [member('usr_c')];
		M.joinRequests = [member('usr_d')];
		M.blocked = [member('usr_e')];
		M.logs = [{ id: 'log_1' }];
		M.memberSearch = 'abc';
		M.reset();
		expect([M.members, M.bans, M.invites, M.joinRequests, M.blocked, M.logs]).toEqual([[], [], [], [], [], []]);
		expect(M.memberSearch).toBe('');
	});
});

describe('group moderation member search', () => {
	test('a search under three characters clears the results without asking', () => {
		vi.useFakeTimers();
		M.members = [member('usr_a')];
		M.memberSearch = 'ab';
		M.search();
		vi.advanceTimersByTime(1000);
		expect(M.members).toEqual([]);
		expect(get).not.toHaveBeenCalled();
	});

	test('rapid typing asks once with the latest query', async () => {
		vi.useFakeTimers();
		answer({ [`${base}/members/search`]: (q) => ({ results: [member('usr_found', String(q.query))] }) });
		for (const text of ['ali', 'alic', 'alice']) {
			M.memberSearch = text;
			M.search();
			await vi.advanceTimersByTimeAsync(50);
		}
		await vi.advanceTimersByTimeAsync(200);
		expect(get).toHaveBeenCalledTimes(1);
		expect(get.mock.calls[0][1].query).toBe('alice');
		expect(M.members.map((r) => r.user?.displayName)).toEqual(['alice']);
	});

	test('a response for an older query is ignored', async () => {
		vi.useFakeTimers();
		const replies: Array<(value: unknown) => void> = [];
		get.mockImplementation(() => new Promise((resolve) => replies.push(resolve)));
		M.memberSearch = 'old';
		M.search();
		await vi.advanceTimersByTimeAsync(200);
		M.memberSearch = 'new';
		M.search();
		await vi.advanceTimersByTimeAsync(200);
		replies[1]({ results: [member('usr_new', 'new')] });
		await vi.advanceTimersByTimeAsync(0);
		replies[0]({ results: [member('usr_old', 'old')] });
		await vi.advanceTimersByTimeAsync(0);
		expect(M.members.map((r) => r.userId)).toEqual(['usr_new']);
	});

	test('with no matches the remaining member pages are loaded and matched', async () => {
		vi.useFakeTimers();
		answer({
			[`${base}/members/usr_me`]: () => undefined,
			[`${base}/members`]: (q) => (q.offset === 0 ? page('early', 100) : [member('usr_zed', 'Zed Late')]),
			[`${base}/members/search`]: () => ({ results: [] })
		});
		await M.getGroupMembers();
		M.memberSearch = 'zed';
		M.search();
		await vi.advanceTimersByTimeAsync(200);
		expect(M.members).toEqual([]);
		await vi.advanceTimersByTimeAsync(1000);
		expect(M.members.map((r) => r.userId)).toEqual(['usr_zed']);
	});

	test('choosing the same sort again reloads nothing', async () => {
		await M.setSortOrder({ ...SORTING_OPTIONS[0] });
		expect(get).not.toHaveBeenCalled();
	});

	test('choosing the same filter again reloads nothing', async () => {
		await M.setFilter(FILTER_EVERYONE);
		expect(get).not.toHaveBeenCalled();
	});

	test('loading all members while already loading does nothing', async () => {
		M.loading = true;
		await M.loadAllGroupMembers();
		expect(get).not.toHaveBeenCalled();
	});
});

describe('group moderation bulk actions', () => {
	test('a bulk action counts its progress and a cancel stops it before the next user', async () => {
		answer({ [`${base}/bans`]: () => [] });
		for (const id of ['usr_a', 'usr_b', 'usr_c']) M.toggle(member(id), true);
		const seen: Array<[number, number]> = [];
		post.mockImplementation(async () => {
			seen.push([M.progressCurrent, M.progressTotal]);
			M.cancelProgress();
		});
		await M.ban();
		expect(seen).toEqual([[1, 3]]);
		expect(toast.success).not.toHaveBeenCalled();
		expect(toast.info).toHaveBeenCalledWith('Cancelled. Completed 1 of 3 actions.');
		expect(post).toHaveBeenCalledTimes(1);
		expect([M.progressCurrent, M.progressTotal]).toEqual([0, 0]);
		expect(M.selected.size).toBe(0);
	});

	test('a self-only selection never announces a ban and a mixed one counts only eligible users', async () => {
		answer({ [`${base}/bans`]: () => [] });
		M.toggle(member('usr_me'), true);
		await M.ban();
		expect(post).not.toHaveBeenCalled();
		expect(toast.success).not.toHaveBeenCalled();
		for (const id of ['usr_me', 'usr_a', 'usr_b']) M.toggle(member(id), true);
		await M.ban();
		expect(post).toHaveBeenCalledTimes(2);
		expect(toast.success).toHaveBeenCalledWith('Group members banned (2)');
	});

	test('unchanged manager notes and roles do not inflate completion counts', async () => {
		const unchanged = { ...member('usr_a'), managerNotes: 'same', roleIds: ['role_a'] };
		M.toggle(unchanged, true);
		M.toggle(member('usr_b'), true);
		await M.saveNote('same');
		expect(toast.success).toHaveBeenCalledWith('Manager notes saved (1)');
		toast.success.mockReset();
		M.toggle(unchanged, true);
		await M.addRoles(['role_a']);
		M.toggle(unchanged, true);
		await M.removeRoles(['role_b']);
		expect(toast.success).not.toHaveBeenCalled();
		expect(del).not.toHaveBeenCalled();
	});

	test('a failed action is excluded from the completion count', async () => {
		answer({ [`${base}/bans`]: () => [] });
		for (const id of ['usr_a', 'usr_b']) M.toggle(member(id), true);
		post.mockRejectedValueOnce(new Error('denied'));
		await M.ban();
		expect(toast.error).toHaveBeenCalledWith(expect.stringContaining('denied'));
		expect(toast.info).toHaveBeenCalledWith('Completed 1 of 2 actions.');
		expect(toast.success).not.toHaveBeenCalled();
	});

	test('kick and ban each need their own group permission, and the star grants every one', () => {
		M.groupRef = { id: 'grp_1', name: 'Group', myMember: { permissions: ['group-members-remove'] } };
		expect(M.can('group-members-remove')).toBe(true);
		expect(M.can('group-bans-manage')).toBe(false);
		M.groupRef = { id: 'grp_1', name: 'Group', myMember: { permissions: ['*'] } };
		expect(M.can('group-bans-manage')).toBe(true);
	});
});

const details = (permissions: string[], name = 'Group') => ({ group: { id: 'grp_1', name, myMember: { permissions } } });
const noLogs = () => ({ results: [], hasNext: false });

describe('upstream #1963 audit log filters', () => {
	test('the date range and the target user are sent with the event types', async () => {
		answer({ [`${base}/audit-logs`]: noLogs });
		M.selectedAuditLogTypes = ['group.member.ban'];
		M.logsStartDate = '2026-06-01T00:00:00.000Z';
		M.logsEndDate = '2026-06-30T23:59:59.999Z';
		M.logsTargetIds = [ALICE];
		await M.getAllGroupLogs();
		expect(get.mock.calls[0][1]).toEqual({ n: 100, offset: 0, eventTypes: 'group.member.ban', startDate: '2026-06-01T00:00:00.000Z', endDate: '2026-06-30T23:59:59.999Z', targetIds: ALICE });
	});

	test('filters that are not set are left out', async () => {
		answer({ [`${base}/audit-logs`]: noLogs });
		await M.getAllGroupLogs();
		expect(get.mock.calls[0][1]).toEqual({ n: 100, offset: 0, eventTypes: undefined, startDate: undefined, endDate: undefined, targetIds: undefined });
	});

	test('the filters go with every page of a load', async () => {
		answer({ [`${base}/audit-logs`]: (q) => ({ results: [{ id: `log_${q.offset}` }], hasNext: q.offset === 0 }) });
		M.logsTargetIds = [ALICE, BOB];
		await M.getAllGroupLogs();
		expect(get.mock.calls.map((c) => [c[1].offset, c[1].targetIds])).toEqual([
			[0, `${ALICE},${BOB}`],
			[100, `${ALICE},${BOB}`]
		]);
	});

	test('confirming a date range stores the local start and end of the picked days and loads', async () => {
		answer({ [`${base}/audit-logs`]: noLogs });
		await M.setLogsDateRange({ year: 2026, month: 6, day: 1 }, { year: 2026, month: 6, day: 30 });
		expect(M.logsStartDate).toBe(new Date(2026, 5, 1, 0, 0, 0, 0).toISOString());
		expect(M.logsEndDate).toBe(new Date(2026, 5, 30, 23, 59, 59, 999).toISOString());
		expect(get.mock.calls[0][1].startDate).toBe(M.logsStartDate);
		expect(get.mock.calls[0][1].endDate).toBe(M.logsEndDate);
	});

	test('clearing the date range drops both dates and loads again', async () => {
		answer({ [`${base}/audit-logs`]: noLogs });
		M.logsStartDate = '2026-06-01T00:00:00.000Z';
		M.logsEndDate = '2026-06-30T23:59:59.999Z';
		await M.clearLogsDateRange();
		expect([M.logsStartDate, M.logsEndDate]).toEqual(['', '']);
		expect(get.mock.calls[0][1].startDate).toBeUndefined();
	});

	test('clearing the user filter keeps the dates and loads again', async () => {
		answer({ [`${base}/audit-logs`]: noLogs });
		M.logsStartDate = '2026-06-01T00:00:00.000Z';
		M.logsTargetIds = [ALICE];
		M.logsTargetDisplayName = 'Alice';
		await M.clearLogsTargetUser();
		expect([M.logsTargetIds, M.logsTargetDisplayName]).toEqual([[], '']);
		expect(get.mock.calls[0][1]).toMatchObject({ startDate: '2026-06-01T00:00:00.000Z', targetIds: undefined });
	});

	test('a picked day without the other sends only that side', () => {
		expect(auditLogDateRange({ year: 2026, month: 6, day: 1 }, undefined)).toEqual({ startDate: new Date(2026, 5, 1).toISOString(), endDate: '' });
		expect(auditLogDateRange(undefined, undefined)).toEqual({ startDate: '', endDate: '' });
	});

	test('the calendar is loaded from the stored moments as local days', () => {
		expect(calendarDayOf(new Date(2026, 5, 30, 23, 59, 59, 999).toISOString())).toEqual({ year: 2026, month: 6, day: 30 });
		expect(calendarDayOf('')).toBeUndefined();
		expect(calendarDayOf('not a date')).toBeUndefined();
	});
});

describe('upstream #1963 audit log loads replace one another', () => {
	test('a newer load replaces an older one that answers late', async () => {
		const replies: Array<(value: unknown) => void> = [];
		get.mockImplementation(() => new Promise((resolve) => replies.push(resolve)));
		const first = M.getAllGroupLogs();
		M.logsTargetIds = [ALICE];
		const second = M.getAllGroupLogs();
		replies[1]({ results: [{ id: 'log_new' }], hasNext: false });
		await second;
		replies[0]({ results: [{ id: 'log_old' }], hasNext: true });
		await first;
		expect(M.logs.map((l) => l.id)).toEqual(['log_new']);
		// The older load stops at the page it was on instead of reading the rest.
		expect(get).toHaveBeenCalledTimes(2);
		expect(M.loading).toBe(false);
	});

	test('the newer load keeps the loading flag while the older one ends', async () => {
		const replies: Array<(value: unknown) => void> = [];
		get.mockImplementation(() => new Promise((resolve) => replies.push(resolve)));
		const first = M.getAllGroupLogs();
		const second = M.getAllGroupLogs();
		replies[0](noLogs());
		await first;
		expect(M.loading).toBe(true);
		replies[1](noLogs());
		await second;
		expect(M.loading).toBe(false);
	});

	test('a reset ends a running load without leaving the loading flag stuck', async () => {
		const replies: Array<(value: unknown) => void> = [];
		get.mockImplementation(() => new Promise((resolve) => replies.push(resolve)));
		const load = M.getAllGroupLogs();
		M.reset();
		replies[0]({ results: [{ id: 'log_stale' }], hasNext: true });
		await load;
		expect(M.logs).toEqual([]);
		expect(get).toHaveBeenCalledTimes(1);
		expect(M.loading).toBe(false);
	});

	test('an older load that fails after a newer one began says nothing', async () => {
		const replies: Array<{ resolve: (value: unknown) => void; reject: (err: unknown) => void }> = [];
		get.mockImplementation(() => new Promise((resolve, reject) => replies.push({ resolve, reject })));
		const first = M.getAllGroupLogs();
		const second = M.getAllGroupLogs();
		replies[0].reject(new Error('down'));
		await first;
		expect(toast.error).not.toHaveBeenCalled();
		replies[1].resolve(noLogs());
		await second;
	});

	test('switching group clears the chosen log types, the dates and the user filter', () => {
		M.selectedAuditLogTypes = ['group.member.ban'];
		M.logsStartDate = '2026-06-01T00:00:00.000Z';
		M.logsEndDate = '2026-06-30T23:59:59.999Z';
		M.logsTargetIds = [ALICE];
		M.logsTargetDisplayName = 'Alice';
		userDialog.isOpen = true;
		showGroupMemberModeration('grp_2');
		expect(M.id).toBe('grp_2');
		expect(M.selectedAuditLogTypes).toEqual([]);
		expect([M.logsStartDate, M.logsEndDate, M.logsTargetIds, M.logsTargetDisplayName]).toEqual(['', '', [], '']);
	});

	test('opening the same group again in the open pop-up keeps the filters', () => {
		M.selectedAuditLogTypes = ['group.member.ban'];
		M.logsTargetIds = [ALICE];
		M.visible = false;
		userDialog.isOpen = true;
		showGroupMemberModeration('grp_1');
		expect(M.selectedAuditLogTypes).toEqual(['group.member.ban']);
		expect(M.logsTargetIds).toEqual([ALICE]);
	});
});

describe('upstream #1963 group history from a row', () => {
	test('switches to the Logs tab filtered to that user and loads', async () => {
		answer({ [`${base}/audit-logs`]: () => ({ results: [{ id: 'log_1', targetId: ALICE }], hasNext: false }) });
		M.activeTab = 'bans';
		await M.showHistory(ALICE, 'Alice');
		expect(M.activeTab).toBe('logs');
		expect(M.logsTargetIds).toEqual([ALICE]);
		expect(M.logsTargetDisplayName).toBe('Alice');
		expect(get.mock.calls[0][1].targetIds).toBe(ALICE);
		expect(M.logs.map((l) => l.id)).toEqual(['log_1']);
	});

	test('the row menu names the user from the member', () => {
		expect(memberDisplayName(member(ALICE, 'Alice'))).toBe('Alice');
		expect(memberDisplayName({ userId: ALICE })).toBe('');
	});

	test('history needs the audit view permission, which the menu item checks', () => {
		M.groupRef = { id: 'grp_1', name: 'Group', myMember: { permissions: ['group-bans-manage'] } };
		expect(M.can('group-audit-view')).toBe(false);
		M.groupRef = { id: 'grp_1', name: 'Group', myMember: { permissions: ['group-audit-view'] } };
		expect(M.can('group-audit-view')).toBe(true);
	});
});

describe('upstream #1963 opening moderation on an invite tab', () => {
	const routes = (permissions: string[]) => ({
		[`${base}/details`]: () => details(permissions),
		[`${base}/audit-log-types`]: () => [],
		[`${base}/invites`]: () => [member('usr_invited')],
		[`${base}/requests`]: (q: Record<string, unknown>) => [member(q.blocked ? 'usr_blocked' : 'usr_asking')]
	});

	test('opens on Invites > Join once the permission is known, and loads the lists', async () => {
		answer(routes(['group-invites-manage']));
		M.visible = false;
		showGroupMemberModeration('grp_1', '', 'join');
		expect(userDialog.openGroupModeration).toHaveBeenCalledWith('grp_1');
		// Until the group is read the invite tab is disabled, so the tool stays on Members.
		expect(M.activeTab).toBe('members');
		await M.loadGroup();
		expect(M.activeTab).toBe('invites');
		expect(M.activeInviteTab).toBe('join');
		await vi.waitFor(() => expect(M.joinRequests.map((r) => r.userId)).toEqual(['usr_asking']));
		expect(M.invites.map((r) => r.userId)).toEqual(['usr_invited']);
		expect(M.blocked.map((r) => r.userId)).toEqual(['usr_blocked']);
	});

	test('without the invite permission it stays on Members and loads no lists', async () => {
		answer(routes(['group-bans-manage']));
		M.visible = false;
		showGroupMemberModeration('grp_1', '', 'join');
		await M.loadGroup();
		expect(M.activeTab).toBe('members');
		expect(get.mock.calls.map((c) => c[0])).toEqual([`${base}/details`]);
		expect(M.loadInvitesOnOpen).toBe(false);
	});

	test('an open without an invite tab loads no invite lists', async () => {
		answer(routes(['*']));
		M.visible = false;
		showGroupMemberModeration('grp_1');
		await M.loadGroup();
		expect(M.activeTab).toBe('members');
		expect(get.mock.calls.some((c) => String(c[0]).endsWith('/requests') || String(c[0]).endsWith('/invites'))).toBe(false);
	});

	test('the same group again returns to the invite sub-tab it was on and keeps its rows', async () => {
		answer(routes(['*']));
		userDialog.isOpen = true;
		M.visible = false;
		M.activeTab = 'invites';
		M.activeInviteTab = 'blocked';
		M.blocked = [member('usr_kept')];
		showGroupMemberModeration('grp_1');
		await M.loadGroup();
		expect(M.activeTab).toBe('invites');
		expect(M.activeInviteTab).toBe('blocked');
		expect(M.blocked.map((r) => r.userId)).toEqual(['usr_kept']);
		expect(get.mock.calls.some((c) => String(c[0]).endsWith('/requests'))).toBe(false);
	});

	test('a tool already showing the group loads it again for the invite tab', async () => {
		answer(routes(['group-invites-manage']));
		userDialog.isOpen = true;
		M.visible = true;
		showGroupMemberModeration('grp_1', '', 'join');
		await vi.waitFor(() => expect(M.activeTab).toBe('invites'));
		expect(M.activeInviteTab).toBe('join');
		expect(get.mock.calls.filter((c) => c[0] === `${base}/details`)).toHaveLength(1);
	});

	test('only the latest open applies its group, even for the same group', async () => {
		const replies: Array<(value: unknown) => void> = [];
		get.mockImplementation((path: string) => (path === `${base}/details` ? new Promise((resolve) => replies.push(resolve)) : Promise.resolve([])));
		M.visible = false;
		userDialog.isOpen = true;
		showGroupMemberModeration('grp_1', '', 'join');
		const first = M.loadGroup();
		showGroupMemberModeration('grp_1');
		const second = M.loadGroup();
		replies[0](details(['*'], 'Older'));
		await first;
		expect(M.groupRef.name).toBe('');
		replies[1](details(['*'], 'Newer'));
		await second;
		expect(M.groupRef.name).toBe('Newer');
		// The older open asked for Join; the newer one did not, so the tool stays on Members.
		expect(M.activeTab).toBe('members');
		expect(get.mock.calls.some((c) => String(c[0]).endsWith('/requests'))).toBe(false);
	});

	test('a group fetched for a tool that has moved to another group is dropped', async () => {
		get.mockImplementation(async (path: string) => {
			if (path === `${base}/details`) {
				M.id = 'grp_2';
				return details(['*'], 'Stale');
			}
			return [];
		});
		await M.loadGroup();
		expect(M.groupRef.name).toBe('');
	});
});

// The original's "Clean up" (af602379): a cleared tool is on Members, not on an Invites tab another
// group may not allow.
describe('clearing the moderation tool', () => {
	test('reset moves the active tab from invites to members', () => {
		M.activeTab = 'invites';
		M.reset();
		expect(M.activeTab).toBe('members');
	});

	test('reset leaves the other tabs alone', () => {
		for (const tab of ['bans', 'logs', 'members']) {
			M.activeTab = tab;
			M.reset();
			expect(M.activeTab).toBe(tab);
		}
	});

	test('opening another group from the invites tab lands on members', () => {
		userDialog.isOpen = true;
		M.activeTab = 'invites';
		M.activeInviteTab = 'join';
		showGroupMemberModeration('grp_2');
		expect(M.activeTab).toBe('members');
		expect(M.inviteTabOnOpen).toBe('');
	});
});

// The original's "Group moderation max date range" (d4a842bb).
describe('audit log date range limit', () => {
	const NOW = new Date(2026, 11, 1, 15, 30);

	test('the range reaches back 182 days', () => {
		expect(AUDIT_LOG_MAX_DAYS).toBe(182);
	});

	test('group history presets the last 182 days through the end of today', () => {
		const range = auditLogHistoryRange(NOW);
		expect(range.startDate).toBe(new Date(2026, 5, 2, 0, 0, 0, 0).toISOString());
		expect(range.endDate).toBe(new Date(2026, 11, 1, 23, 59, 59, 999).toISOString());
	});

	test('showing a user history sends that range', async () => {
		vi.useFakeTimers({ toFake: ['Date'] });
		vi.setSystemTime(NOW);
		answer({ [`${base}/audit-logs`]: noLogs });
		await M.showHistory(ALICE, 'Alice');
		expect(get.mock.calls[0][1]).toMatchObject({ startDate: new Date(2026, 5, 2).toISOString(), endDate: new Date(2026, 11, 1, 23, 59, 59, 999).toISOString(), targetIds: ALICE });
	});

	test('the text under the calendar names the picked days, an ellipsis for one not picked, or that none is', () => {
		const format = (time: number) => new Date(time).toISOString().slice(0, 10);
		const day = (d: number) => ({ year: 2026, month: 6, day: d });
		const iso = (d: number) => format(new Date(2026, 5, d).getTime());
		expect(auditLogRangeText(undefined, undefined, format)).toBe('No date range selected');
		expect(auditLogRangeText(day(3), undefined, format)).toBe(`${iso(3)} – …`);
		expect(auditLogRangeText(day(3), day(9), format)).toBe(`${iso(3)} – ${iso(9)}`);
	});
});

// The original's "Pause member loading" (b83d03cb), in the moderation tool's Members tab.
describe('pausing the moderation member load', () => {
	const offsets = () => get.mock.calls.filter((c) => c[0] === `${base}/members`).map((c) => c[1].offset);
	const members = () =>
		answer({
			[`${base}/members/usr_me`]: () => undefined,
			[`${base}/members`]: (q) => page(`p${q.offset}_`, 100),
			[`${base}/bans`]: () => []
		});

	test('pause stops the loop and pressing again resumes from the current offset', async () => {
		vi.useFakeTimers();
		members();
		const run = M.loadAllGroupMembers();
		await vi.advanceTimersByTimeAsync(1000);
		expect(M.loadAll.active).toBe(true);
		expect(offsets()).toEqual([0, 100]);
		M.stopLoadAllGroupMembers();
		await run;
		expect(M.loadAll.active).toBe(false);
		expect(M.loading).toBe(false);
		await vi.advanceTimersByTimeAsync(5000);
		expect(offsets()).toEqual([0, 100]);
		expect(M.members).toHaveLength(200);

		const again = M.loadAllGroupMembers();
		await vi.advanceTimersByTimeAsync(1000);
		expect(offsets()).toEqual([0, 100, 200]);
		expect(M.members).toHaveLength(300);
		M.stopLoadAllGroupMembers();
		await again;
	});

	test('a kick restarts a paused load from the first page', async () => {
		vi.useFakeTimers();
		members();
		const run = M.loadAllGroupMembers();
		await vi.advanceTimersByTimeAsync(1000);
		M.stopLoadAllGroupMembers();
		await run;
		M.toggle(member('usr_p0_1'), true);
		await M.kick();
		await vi.advanceTimersByTimeAsync(0);
		expect(del).toHaveBeenCalledWith(`${base}/members/usr_p0_1`);
		expect(offsets()).toEqual([0, 100, 0]);
		expect(M.loadAll.active).toBe(true);
		M.stopLoadAllGroupMembers();
		await vi.advanceTimersByTimeAsync(0);
	});

	test('a sort change cancels a running load and reads the first page in the new order', async () => {
		vi.useFakeTimers();
		members();
		const run = M.loadAllGroupMembers();
		await vi.advanceTimersByTimeAsync(0);
		expect(M.loadAll.active).toBe(true);
		await M.setSortOrder(SORTING_OPTIONS[1]);
		await run;
		expect(M.loadAll.active).toBe(false);
		await vi.advanceTimersByTimeAsync(5000);
		expect(offsets()).toEqual([0, 0]);
		expect(get.mock.calls.filter((c) => c[0] === `${base}/members`).map((c) => c[1].sort)).toEqual(['joinedAt:desc', 'joinedAt:asc']);
	});

	test('a filter change cancels a running load', async () => {
		vi.useFakeTimers();
		members();
		const run = M.loadAllGroupMembers();
		await vi.advanceTimersByTimeAsync(0);
		await M.setFilter({ name: 'Role', id: 'grol_1' });
		await run;
		expect(M.loadAll.active).toBe(false);
		await vi.advanceTimersByTimeAsync(5000);
		expect(offsets()).toEqual([0, 0]);
	});

	test('a reset cancels a running load and leaves nothing to resume', async () => {
		vi.useFakeTimers();
		members();
		const run = M.loadAllGroupMembers();
		await vi.advanceTimersByTimeAsync(1000);
		M.reset();
		await run;
		expect(M.loadAll.active).toBe(false);
		const again = M.loadAllGroupMembers();
		await vi.advanceTimersByTimeAsync(0);
		expect(offsets()).toEqual([0, 100, 0]);
		M.stopLoadAllGroupMembers();
		await again;
	});
});

describe('upstream #1965 moderator filter on the audit logs', () => {
	test('the chosen moderator is sent as actorIds with the other filters', async () => {
		answer({ [`${base}/audit-logs`]: noLogs });
		M.logsTargetIds = [ALICE];
		await M.setLogsActor(BOB, 'Bob');
		expect([M.logsActorIds, M.logsActorDisplayName]).toEqual([[BOB], 'Bob']);
		expect(get.mock.calls[0][1]).toMatchObject({ targetIds: ALICE, actorIds: BOB });
	});

	test('clearing the moderator keeps the other filters and loads again', async () => {
		answer({ [`${base}/audit-logs`]: noLogs });
		M.logsTargetIds = [ALICE];
		M.logsActorIds = [BOB];
		M.logsActorDisplayName = 'Bob';
		await M.clearLogsActor();
		expect([M.logsActorIds, M.logsActorDisplayName]).toEqual([[], '']);
		expect(get.mock.calls[0][1]).toMatchObject({ targetIds: ALICE, actorIds: undefined });
	});

	test('the choices are the actors in the loaded rows, each once, in the order they appear', () => {
		expect(
			auditLogActors([
				{ id: 'log_1', actorId: BOB, actorDisplayName: 'Bob' },
				{ id: 'log_2', actorId: null },
				{ id: 'log_3', actorId: ALICE, actorDisplayName: 'Alice' },
				{ id: 'log_4', actorId: BOB, actorDisplayName: 'Bob again' }
			])
		).toEqual([
			{ actorId: BOB, actorDisplayName: 'Bob' },
			{ actorId: ALICE, actorDisplayName: 'Alice' }
		]);
	});

	test("a row's Group History drops the moderator filter, as the original", async () => {
		answer({ [`${base}/audit-logs`]: noLogs });
		M.logsActorIds = [BOB];
		M.logsActorDisplayName = 'Bob';
		await M.showHistory(ALICE, 'Alice');
		expect([M.logsActorIds, M.logsActorDisplayName]).toEqual([[], '']);
		expect(get.mock.calls[0][1].actorIds).toBeUndefined();
	});

	test('switching group clears the moderator filter', () => {
		M.logsActorIds = [BOB];
		M.logsActorDisplayName = 'Bob';
		M.reset();
		expect([M.logsActorIds, M.logsActorDisplayName]).toEqual([[], '']);
	});
});

describe('upstream #1966 group history from Moderate Group', () => {
	test('the button needs a user and audit-log rights in the first picked group', () => {
		const groups = [
			{ id: 'grp_a', permissions: ['group-audit-view'] },
			{ id: 'grp_b', permissions: ['group-bans-manage'] },
			{ id: 'grp_c', permissions: ['*'] }
		];
		expect(canViewGroupHistory('usr_x', groups, ['grp_a', 'grp_b'])).toBe(true);
		expect(canViewGroupHistory('usr_x', groups, ['grp_c'])).toBe(true);
		expect(canViewGroupHistory('usr_x', groups, ['grp_b', 'grp_a'])).toBe(false);
		expect(canViewGroupHistory('usr_x', groups, [])).toBe(false);
		expect(canViewGroupHistory('', groups, ['grp_a'])).toBe(false);
		expect(canViewGroupHistory('usr_x', [{ id: 'grp_a', permissions: null }], ['grp_a'])).toBe(false);
	});

	const routes = (permissions: string[]) => ({
		[`${base}/details`]: () => details(permissions),
		[`${base}/audit-log-types`]: () => [],
		[`${base}/audit-logs`]: () => ({ results: [{ id: 'log_1', targetId: ALICE }], hasNext: false })
	});

	test('opens on the Logs tab filtered to the user once the audit view permission is known', async () => {
		answer(routes(['group-audit-view']));
		M.visible = false;
		showGroupMemberModeration('grp_1', '', '', { id: ALICE, displayName: 'Alice' });
		expect(M.activeTab).toBe('members');
		await M.loadGroup();
		expect(M.activeTab).toBe('logs');
		expect([M.logsTargetIds, M.logsTargetDisplayName]).toEqual([[ALICE], 'Alice']);
		await vi.waitFor(() => expect(M.logs.map((l) => l.id)).toEqual(['log_1']));
		expect(get.mock.calls.find((c) => c[0] === `${base}/audit-logs`)?.[1].targetIds).toBe(ALICE);
		expect(M.historyUserOnOpen).toBeNull();
		// Group History selects nobody, unlike Moderation Tools.
		expect(M.openWithUserId).toBe('');
	});

	test('without the audit view permission it stays on Members and reads no logs', async () => {
		answer(routes(['group-bans-manage']));
		M.visible = false;
		showGroupMemberModeration('grp_1', '', '', { id: ALICE, displayName: 'Alice' });
		await M.loadGroup();
		expect(M.activeTab).toBe('members');
		expect(get.mock.calls.some((c) => c[0] === `${base}/audit-logs`)).toBe(false);
		expect(M.historyUserOnOpen).toBeNull();
	});
});
