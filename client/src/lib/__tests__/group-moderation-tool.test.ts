import { beforeEach, describe, expect, test, vi } from 'vitest';

const get = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/client.js', async (actual) => ({ ...(await actual<typeof import('#lib/api/client.js')>()), api: { get, post: vi.fn(), put: vi.fn(), delete: vi.fn() } }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => {
	const vrchatAuth = { ownerUserId: 'usr_me' };
	return { vrchatAuth, ownPath: (rest = '') => `/1/accounts/${encodeURIComponent(vrchatAuth.ownerUserId)}${rest}` };
});
vi.mock('#lib/people/user-dialog.svelte.js', () => ({ userDialog: { setLabel: vi.fn(), isOpen: false, openGroupModeration: vi.fn() } }));
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));

import { filterModerationGroups, GroupModerationTool, JOIN_REQUEST_CAP, joinRequestCount } from '../groups/group-moderation-tool.svelte.js';
import { tools } from '../nav/tools.js';

const base = '/1/accounts/usr_me';
const group = (id: string, name: string, permissions: string[]) => ({ id, name, iconUrl: null, permissions });
const requests = (count: number) => Array.from({ length: count }, (_, i) => ({ userId: `usr_${i}` }));

const GROUPS = [
	group('grp_invites', 'Invite Managers', ['group-invites-manage']),
	group('grp_bans', 'Ban Hammer', ['group-bans-manage']),
	group('grp_owner', 'Owned Club', ['*']),
	group('grp_plain', 'Just A Member', ['group-instance-join'])
];

beforeEach(() => {
	get.mockReset();
	toast.error.mockReset();
});

function answer(counts: Record<string, number | Error>, groups = GROUPS) {
	get.mockImplementation(async (path: string) => {
		if (path === `${base}/instances/options`) return { groups };
		const id = /\/groups\/([^/]+)\/requests$/.exec(path)?.[1];
		if (!id || !(id in counts)) throw new Error(`unexpected GET ${path}`);
		const found = counts[id];
		if (found instanceof Error) throw found;
		return requests(found);
	});
}

describe('upstream #1963 group moderation tool', () => {
	test('the tool is in the Group category of Tools', () => {
		const tool = tools.find((t) => t.key === 'group-moderation');
		expect(tool).toMatchObject({ category: 'group', kind: 'dialog', icon: 'ri-shield-user-line' });
		expect(tool?.title).toBe('Group Moderation');
		expect(tool?.description).toBe('Open moderation for groups you manage and see pending join requests');
	});

	test('lists only the groups the account can moderate', async () => {
		answer({ grp_invites: 2, grp_owner: 0 });
		const tool = new GroupModerationTool();
		await tool.open();
		expect(tool.groups.map((g) => g.id)).toEqual(['grp_invites', 'grp_bans', 'grp_owner']);
		expect(tool.loading).toBe(false);
	});

	test('counts join requests only where the account manages invites, one page of 100 each', async () => {
		answer({ grp_invites: 2, grp_owner: 0 });
		const tool = new GroupModerationTool();
		await tool.open();
		expect(tool.counts).toEqual({ grp_invites: 2, grp_owner: 0 });
		const counted = get.mock.calls.filter((c) => String(c[0]).endsWith('/requests'));
		expect(counted.map((c) => c[0])).toEqual([`${base}/groups/grp_invites/requests`, `${base}/groups/grp_owner/requests`]);
		expect(counted[0][1]).toEqual({ n: 100, offset: 0, blocked: false });
	});

	test('a full page shows as 100+', async () => {
		answer({ grp_invites: JOIN_REQUEST_CAP, grp_owner: 99 });
		const tool = new GroupModerationTool();
		await tool.open();
		expect(tool.counts).toEqual({ grp_invites: '100+', grp_owner: 99 });
		expect(joinRequestCount(250)).toBe('100+');
		expect(joinRequestCount(0)).toBe(0);
	});

	test('the groups are counted one at a time', async () => {
		let pending = 0;
		let most = 0;
		get.mockImplementation(async (path: string) => {
			if (path.endsWith('/instances/options')) return { groups: GROUPS };
			pending++;
			most = Math.max(most, pending);
			await Promise.resolve();
			pending--;
			return [];
		});
		const tool = new GroupModerationTool();
		await tool.open();
		expect(most).toBe(1);
	});

	test('a group whose count fails shows none, the others still count, and the failure is said', async () => {
		answer({ grp_invites: new Error('down'), grp_owner: 3 });
		const tool = new GroupModerationTool();
		await tool.open();
		expect(tool.counts).toEqual({ grp_owner: 3 });
		expect(toast.error).toHaveBeenCalledTimes(1);
		expect(tool.loading).toBe(false);
	});

	test('refresh counts again without reading the groups again', async () => {
		answer({ grp_invites: 1, grp_owner: 1 });
		const tool = new GroupModerationTool();
		await tool.open();
		answer({ grp_invites: 5, grp_owner: 1 });
		get.mockClear();
		await tool.loadCounts();
		expect(tool.counts).toEqual({ grp_invites: 5, grp_owner: 1 });
		expect(get.mock.calls.some((c) => String(c[0]).endsWith('/instances/options'))).toBe(false);
	});

	test('closing stops the counting before the next group', async () => {
		const tool = new GroupModerationTool();
		get.mockImplementation(async (path: string) => {
			if (path.endsWith('/instances/options')) return { groups: GROUPS };
			tool.close();
			return requests(1);
		});
		await tool.open();
		expect(get.mock.calls.filter((c) => String(c[0]).endsWith('/requests'))).toHaveLength(1);
		expect(tool.loading).toBe(false);
	});

	test('a count that answers after a newer load began is dropped', async () => {
		const replies: Array<(value: unknown) => void> = [];
		const tool = new GroupModerationTool();
		tool.visible = true;
		tool.groups = [GROUPS[0]];
		get.mockImplementation(() => new Promise((resolve) => replies.push(resolve)));
		const first = tool.loadCounts();
		const second = tool.loadCounts();
		replies[1](requests(7));
		await second;
		replies[0](requests(1));
		await first;
		expect(tool.counts).toEqual({ grp_invites: 7 });
		expect(tool.loading).toBe(false);
	});

	test('the search narrows the groups by name, in any case', () => {
		expect(filterModerationGroups(GROUPS, '  ban ').map((g) => g.id)).toEqual(['grp_bans']);
		expect(filterModerationGroups(GROUPS, 'CLUB').map((g) => g.id)).toEqual(['grp_owner']);
		expect(filterModerationGroups(GROUPS, '')).toHaveLength(GROUPS.length);
		const tool = new GroupModerationTool();
		tool.groups = GROUPS.slice(0, 3);
		tool.search = 'invite';
		expect(tool.filtered.map((g) => g.id)).toEqual(['grp_invites']);
	});

	test('a failed read of the groups is said and leaves the tool idle', async () => {
		get.mockRejectedValue(new Error('down'));
		const tool = new GroupModerationTool();
		await tool.open();
		expect(tool.groups).toEqual([]);
		expect(toast.error).toHaveBeenCalledTimes(1);
		expect(tool.loading).toBe(false);
	});
});
