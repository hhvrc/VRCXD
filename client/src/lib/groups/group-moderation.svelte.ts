import { m } from '#lib/paraglide/messages.js';
import { SvelteMap } from 'svelte/reactivity';
import { toast } from 'svelte-sonner';
import { api } from '#lib/api/client.js';
import { getStoredOrFresh } from '#lib/api/stored-or-fresh.js';
import { userDialog } from '#lib/people/user-dialog.svelte.js';
import { vrchatAuth, ownPath } from '#lib/api/vrchat-auth.svelte.js';
import { toastError } from '#lib/helpers/feedback.js';
import { formatDateFilter } from '#lib/helpers/format.js';
import { hasPermission, type GroupMemberUser, type GroupRole } from '#lib/groups/group-dialog.svelte.js';
import { GroupMemberPager } from '#lib/groups/group-member-pager.svelte.js';

// The original's group member moderation state (groupStore.groupMemberModeration with
// useGroupModerationData, useGroupModerationSelection and useGroupBatchOperations). It lives outside
// the component, as the original's store does, so going to a user from a table and back along the
// crumbs finds the tables and the selection as they were.

/** The user inside a member row: the same shape the group pop-up's members carry. */
export type ModUser = GroupMemberUser;

export type ModMember = {
	id?: string;
	groupId?: string;
	userId: string;
	roleIds?: string[];
	mRoleIds?: string[];
	membershipStatus?: string | null;
	visibility?: string | null;
	managerNotes?: string | null;
	joinedAt?: string | null;
	bannedAt?: string | null;
	createdAt?: string | null;
	user?: ModUser | null;
};

export type ModRole = Pick<GroupRole, 'id' | 'name' | 'defaultRole'>;

export type ModGroup = {
	id: string;
	name: string;
	memberCount?: number;
	roles?: ModRole[] | null;
	myMember?: { permissions?: string[] } | null;
};

export type AuditLog = {
	id?: string | null;
	created_at?: string | null;
	groupId?: string | null;
	actorId?: string | null;
	actorDisplayName?: string | null;
	targetId?: string | null;
	eventType?: string | null;
	description?: string | null;
	data?: unknown;
};

export function auditLogValue(row: AuditLog, key: string): string {
	if (key === 'data') return JSON.stringify(row.data) ?? '';
	return String((row as Record<string, unknown>)[key] ?? '');
}

export type MemberSort = { name: string; value: string };
export type MemberFilter = { name: string; id: string | null };

export const SORTING_OPTIONS: MemberSort[] = [
	{ get name() { return m.dialog_group_members_sorting_joined_at_desc(); }, value: 'joinedAt:desc' },
	{ get name() { return m.dialog_group_members_sorting_joined_at_asc(); }, value: 'joinedAt:asc' }
];
export const FILTER_EVERYONE: MemberFilter = { get name() { return m.dialog_group_tags_everyone(); }, id: null };
export const FILTER_OPTIONS: MemberFilter[] = [FILTER_EVERYONE, { get name() { return m.dialog_group_members_filters_users_with_no_role(); }, id: '' }];

const MODERATION_PERMISSIONS = [
	'group-invites-manage',
	'group-moderates-manage',
	'group-audit-view',
	'group-bans-manage',
	'group-data-manage',
	'group-members-manage',
	'group-members-remove',
	'group-roles-assign',
	'group-roles-manage',
	'group-default-role-manage',
	'group-announcement-manage',
	'group-calendar-manage'
];

/** The original's hasGroupModerationPermission: any of the permissions the tool has a use for. */
export function hasModerationPermission(permissions: readonly string[] | null | undefined): boolean {
	return MODERATION_PERMISSIONS.some((p) => hasPermission(permissions, p));
}

/**
 * Moderate Group's Group History button (upstream #1966): there is a user to look up and the first
 * picked group lets the account read its audit log.
 */
export function canViewGroupHistory(
	userId: string | null | undefined,
	groups: readonly { id: string; permissions?: readonly string[] | null }[],
	pickedIds: readonly string[]
): boolean {
	return !!userId && hasPermission(groups.find((g) => g.id === pickedIds[0])?.permissions, 'group-audit-view');
}

/** 'group.member.ban' to 'Member Ban'. */
export function auditLogTypeName(type: string): string {
	if (!type) return '';
	return type
		.replace('group.', '')
		.replace(/\./g, ' ')
		.replace(/\b\w/g, (l) => l.toUpperCase());
}

export function resolveRoleNames(roleIds: string[] | null | undefined, roles: ModRole[] | null | undefined): string {
	const names: string[] = [];
	for (const id of roleIds ?? []) {
		const role = (roles ?? []).find((r) => r?.id === id);
		if (role?.name) names.push(role.name);
	}
	return names.join(', ');
}

/** The original's AUDIT_LOG_MAX_DAYS: how far back the Logs tab's date range may reach. */
export const AUDIT_LOG_MAX_DAYS = 182;

/** A calendar day as the date picker gives it (a month counts from 1). */
export type CalendarDay = { year: number; month: number; day: number };

/**
 * The original's applyDateFilter: the picked days as the moments sent to VRChat, from the local
 * start of the first to the local end of the last. A side that is not picked is ''.
 */
export function auditLogDateRange(start: CalendarDay | undefined, end: CalendarDay | undefined): { startDate: string; endDate: string } {
	return {
		startDate: start ? new Date(start.year, start.month - 1, start.day, 0, 0, 0, 0).toISOString() : '',
		endDate: end ? new Date(end.year, end.month - 1, end.day, 23, 59, 59, 999).toISOString() : ''
	};
}

/** What Group History presets, as the original's handleShowHistory: the last AUDIT_LOG_MAX_DAYS days, through the end of today. */
export function auditLogHistoryRange(now = new Date()): { startDate: string; endDate: string } {
	return {
		startDate: new Date(now.getFullYear(), now.getMonth(), now.getDate() - AUDIT_LOG_MAX_DAYS, 0, 0, 0, 0).toISOString(),
		endDate: new Date(now.getFullYear(), now.getMonth(), now.getDate(), 23, 59, 59, 999).toISOString()
	};
}

/** The local calendar day of a stored moment, which the calendar is loaded from when it opens. */
export function calendarDayOf(moment: string | Date): CalendarDay | undefined {
	if (!moment) return undefined;
	const date = new Date(moment);
	if (isNaN(date.getTime())) return undefined;
	return { year: date.getFullYear(), month: date.getMonth() + 1, day: date.getDate() };
}

/** The original's selectedRangeText, under the calendar: both days, an ellipsis for one not picked yet, or that none is. */
export function auditLogRangeText(
	start: CalendarDay | undefined,
	end: CalendarDay | undefined,
	format: (time: number) => string = (time) => formatDateFilter(time, 'date')
): string {
	if (!start && !end) return m.dialog_group_member_moderation_date_range_none();
	const text = (day: CalendarDay | undefined) => (day ? format(new Date(day.year, day.month - 1, day.day).getTime()) : '\u2026');
	return `${text(start)} \u2013 ${text(end)}`;
}

/**
 * The Moderator filter's choices, as the original's GroupModerationLogsTab lists them: each actor in
 * the loaded rows once, in the order they first appear. No request is made for it, so the other
 * filters narrow it.
 */
export function auditLogActors(rows: readonly AuditLog[]): { actorId: string; actorDisplayName: string }[] {
	const byId = new Map<string, { actorId: string; actorDisplayName: string }>();
	for (const row of rows) {
		if (row?.actorId && !byId.has(row.actorId)) byId.set(row.actorId, { actorId: row.actorId, actorDisplayName: row.actorDisplayName ?? row.actorId });
	}
	return [...byId.values()];
}

/** The name the row menu passes on: the member's user, as the original's GroupModerationRowMenu. */
export function memberDisplayName(member: ModMember): string {
	return member.user?.displayName ?? '';
}

const USER_ID = /usr_[0-9A-Fa-f]{8}-([0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}/g;

type BatchOptions = {
	action: (user: ModMember, groupId: string) => Promise<unknown>;
	successMessage: (input: { count: number }) => string;
	errorMessage: string;
	skipSelf?: boolean;
	needed?: (user: ModMember) => boolean;
	onComplete?: () => void;
};

class GroupModeration {
	id = $state('');
	groupRef = $state<ModGroup>({ id: '', name: '' });
	auditLogTypes = $state<string[]>([]);
	openWithUserId = '';
	/** The component is showing; the paging loops stop when it goes. */
	visible = $state(false);
	activeTab = $state('members');
	activeInviteTab = $state('sent');
	/** Set by an explicit invite open (the Tools count, a notification): the lists load once the group is known. */
	loadInvitesOnOpen = false;
	/** The invite sub-tab to open on once the group's permissions are known. */
	inviteTabOnOpen = '';
	/** The user whose Group History to show once the group's permissions are known, as the original's openWithHistoryUser. */
	historyUserOnOpen: { id: string; displayName: string } | null = null;

	selected = new SvelteMap<string, ModMember>();
	bans = $state<ModMember[]>([]);
	get shownBans() {
		const q = this.bansSearch.trim().toLowerCase();
		return q ? this.bans.filter((r) => (r.user?.displayName ?? '').toLowerCase().includes(q)) : this.bans;
	}
	invites = $state<ModMember[]>([]);
	joinRequests = $state<ModMember[]>([]);
	blocked = $state<ModMember[]>([]);
	logs = $state<AuditLog[]>([]);
	bansSearch = $state('');
	logsSearch = $state('');
	// The Logs filters live here, as the original keeps them in tables.logs: they outlive the tab and
	// reset() clears them when the tool turns to another group.
	selectedAuditLogTypes = $state<string[]>([]);
	logsStartDate = $state('');
	logsEndDate = $state('');
	logsTargetIds = $state<string[]>([]);
	logsTargetDisplayName = $state('');
	logsActorIds = $state<string[]>([]);
	logsActorDisplayName = $state('');

	loading = $state(false);
	memberFilter = $state<MemberFilter>(FILTER_EVERYONE);
	memberSortOrder = $state<MemberSort>(SORTING_OPTIONS[0]);
	progressCurrent = $state(0);
	cancelled = $state(false);
	progressTotal = $state(0);

	#openRequest = 0;
	// Two counters, as the original's requestId and logsLoadId: reset() ends a running logs load
	// through the first, and only a load moves the second, so a reset mid-load can't leave the
	// loading flag stuck.
	#logsRequest = 0;
	#logsLoad = 0;

	// The Members table is the pager's results: every page read sets it to the loaded members, and
	// a search to what it found.
	readonly #members = new GroupMemberPager<ModMember>(
		{
			base: () => this.#path(''),
			groupId: () => this.id,
			ownerId: () => vrchatAuth.ownerUserId,
			isOpen: () => this.visible,
			isLoading: () => this.loading,
			setLoading: (loading) => (this.loading = loading),
			restart: () => this.getGroupMembers(),
			// A page the search reads fails quietly, as in the original.
			onError: (err, searching) => {
				if (!searching) toastError(err);
			}
		},
		{ pagesAreResults: true }
	);

	get members(): ModMember[] {
		return this.#members.results;
	}
	set members(value: ModMember[]) {
		this.#members.results = value;
	}

	get memberSearch(): string {
		return this.#members.search;
	}
	set memberSearch(value: string) {
		this.#members.search = value;
	}

	/** Load all members and its Pause; `loadAll.active` turns the refresh button into the pause. */
	get loadAll() {
		return this.#members.loadAll;
	}

	get permissions(): string[] {
		return this.groupRef.myMember?.permissions ?? [];
	}

	can(permission: string): boolean {
		return hasPermission(this.permissions, permission);
	}

	get selectedUsers(): ModMember[] {
		return [...this.selected.values()];
	}

	#path(rest: string): string {
		return ownPath(`/groups/${encodeURIComponent(this.id)}${rest}`);
	}

	/** The original's clearGroupMemberModerationDialog, plus what a different group must not keep. */
	reset() {
		this.#members.clear();
		this.bans = [];
		this.invites = [];
		this.joinRequests = [];
		this.blocked = [];
		this.logs = [];
		this.selectedAuditLogTypes = [];
		this.logsStartDate = '';
		this.logsEndDate = '';
		this.logsTargetIds = [];
		this.logsTargetDisplayName = '';
		this.logsActorIds = [];
		this.logsActorDisplayName = '';
		this.#logsRequest++;
		// Another group may not let this account see invites; Members is the tab every group has.
		if (this.activeTab === 'invites') this.activeTab = 'members';
	}

	/**
	 * Loads the group and, with the audit view permission, its log types. Only the latest call
	 * applies what it fetched, even when the same group is opened twice, as the original's
	 * moderationOpenRequestId.
	 */
	async loadGroup() {
		const groupId = this.id;
		const request = ++this.#openRequest;
		this.groupRef = { id: groupId, name: '' };
		this.auditLogTypes = [];
		try {
			const details = await api.get<{ group: ModGroup }>(`${this.#path('')}/details`);
			if (request !== this.#openRequest || groupId !== this.id) return;
			this.groupRef = details.group;
			// The invite tab is chosen only now that the permissions are known: before, its trigger is
			// disabled and the tab could not be selected.
			if (this.inviteTabOnOpen && this.can('group-invites-manage')) {
				this.activeTab = 'invites';
				this.activeInviteTab = this.inviteTabOnOpen;
			}
			this.inviteTabOnOpen = '';
			if (this.loadInvitesOnOpen && this.activeTab === 'invites') void this.getAllGroupInvitesAndJoinRequests(groupId);
			this.loadInvitesOnOpen = false;
			// Group History from Moderate Group, which needs the audit view permission the group just told.
			const historyUser = this.historyUserOnOpen;
			this.historyUserOnOpen = null;
			if (historyUser && this.can('group-audit-view')) void this.showHistory(historyUser.id, historyUser.displayName);
			userDialog.setLabel(groupId, details.group.name || groupId);
			if (this.can('group-audit-view')) {
				const types = await api.get<string[]>(this.#path('/audit-log-types'));
				if (request === this.#openRequest && groupId === this.id) this.auditLogTypes = types;
			}
		} catch (err) {
			toastError(err);
		}
	}

	// ── Members ──────────────────────────────────────────────────

	async getGroupMembers() {
		// Starting the list over (a sort, a filter, a refresh) ends a running load of every page.
		this.#members.restart(this.memberSortOrder.value || 'joinedAt:desc', this.memberFilter.id);
		const me = vrchatAuth.ownerUserId;
		const self = await api.get<ModMember | undefined>(this.#path(`/members/${encodeURIComponent(me)}`));
		if (self && this.memberFilter.id === null) this.#members.loaded = [self];
		await this.#members.loadMore();
	}

	/**
	 * Every page, a second apart. After a pause it goes on from the page it stopped at; `restart`
	 * (after a kick, whose members are gone from every page) starts from the first.
	 */
	async loadAllGroupMembers(options: { restart?: boolean } = {}) {
		try {
			await this.loadAll.start(options);
		} catch (err) {
			toastError(err);
		}
	}

	/** The Pause the refresh button becomes while every page loads. */
	stopLoadAllGroupMembers() {
		this.loadAll.stop();
	}

	async setSortOrder(sort: MemberSort) {
		if (this.memberSortOrder.value === sort.value) return;
		this.memberSortOrder = sort;
		await this.getGroupMembers().catch(toastError);
	}

	async setFilter(filter: MemberFilter) {
		if (this.memberFilter.id === filter.id && this.memberFilter.name === filter.name) return;
		this.memberFilter = filter;
		await this.getGroupMembers().catch(toastError);
	}

	/** Typing in the members search: under three characters shows nothing, otherwise searches after 200 ms. */
	search() {
		this.#members.onSearch();
	}

	// ── Bans, invites, join requests, blocked, logs ──────────────

	async #loadPages(groupId: string, path: string, query: Record<string, string | number | boolean>, failure: string): Promise<ModMember[] | undefined> {
		const fetched: ModMember[] = [];
		let offset = 0;
		this.loading = true;
		try {
			// 50 pages of 100, 5000 at most, as the original.
			for (let i = 0; i < 50; i++) {
				const page = await api.get<ModMember[]>(ownPath(`/groups/${encodeURIComponent(groupId)}${path}`), { ...query, n: 100, offset });
				if (groupId !== this.id) return undefined;
				fetched.push(...page);
				offset += 100;
				if (page.length < 100 || !this.visible) break;
			}
			return fetched;
		} catch {
			toast.error(failure);
			return undefined;
		} finally {
			this.loading = false;
		}
	}

	async getAllGroupBans(groupId = this.id) {
		this.bans = [];
		const found = await this.#loadPages(groupId, '/bans', {}, 'Failed to get group bans');
		if (found) this.bans = found;
	}

	async getAllGroupInvitesAndJoinRequests(groupId = this.id) {
		this.invites = [];
		this.joinRequests = [];
		this.blocked = [];
		await Promise.all([
			this.#loadPages(groupId, '/invites', {}, 'Failed to get group invites').then((found) => found && (this.invites = found)),
			this.#loadPages(groupId, '/requests', { blocked: false }, 'Failed to get group join requests').then((found) => found && (this.joinRequests = found)),
			this.#loadPages(groupId, '/requests', { blocked: true }, 'Failed to get group join requests').then((found) => found && (this.blocked = found))
		]);
	}

	/** Loads the logs the filters kept here match; a narrower range reads fewer of the up to 50 pages. */
	async getAllGroupLogs(groupId = this.id) {
		const request = ++this.#logsRequest;
		const load = ++this.#logsLoad;
		const eventTypes = this.selectedAuditLogTypes;
		const startDate = this.logsStartDate;
		const endDate = this.logsEndDate;
		const targetIds = this.logsTargetIds;
		const actorIds = this.logsActorIds;
		this.logs = [];
		const fetched: AuditLog[] = [];
		let offset = 0;
		this.loading = true;
		try {
			for (let i = 0; i < 50; i++) {
				const page = await api.get<{ results: AuditLog[]; hasNext: boolean }>(ownPath(`/groups/${encodeURIComponent(groupId)}/audit-logs`), {
					n: 100,
					offset,
					eventTypes: eventTypes.length ? eventTypes.join(',') : undefined,
					startDate: startDate || undefined,
					endDate: endDate || undefined,
					targetIds: targetIds.length ? targetIds.join(',') : undefined,
					actorIds: actorIds.length ? actorIds.join(',') : undefined
				});
				// A newer load (another filter, say) or a reset replaced this one.
				if (request !== this.#logsRequest) return;
				if (groupId !== this.id) return;
				for (const entry of page.results) {
					if (!fetched.some((e) => e.id === entry.id)) fetched.push(entry);
				}
				offset += 100;
				if (!page.hasNext || !this.visible) break;
			}
			this.logs = fetched;
		} catch {
			if (request === this.#logsRequest) toast.error('Failed to get group logs');
		} finally {
			if (load === this.#logsLoad) this.loading = false;
		}
	}

	/** The date range's Confirm: the picked days become the filter and the logs load again. */
	setLogsDateRange(start: CalendarDay | undefined, end: CalendarDay | undefined) {
		const range = auditLogDateRange(start, end);
		this.logsStartDate = range.startDate;
		this.logsEndDate = range.endDate;
		return this.getAllGroupLogs();
	}

	clearLogsDateRange() {
		return this.setLogsDateRange(undefined, undefined);
	}

	clearLogsTargetUser() {
		this.logsTargetIds = [];
		this.logsTargetDisplayName = '';
		return this.getAllGroupLogs();
	}

	/** The Moderator filter and the row menu's Show Moderator Actions: only what this moderator did. */
	setLogsActor(actorId: string, displayName: string) {
		this.logsActorIds = [actorId];
		this.logsActorDisplayName = displayName;
		return this.getAllGroupLogs();
	}

	clearLogsActor() {
		this.logsActorIds = [];
		this.logsActorDisplayName = '';
		return this.getAllGroupLogs();
	}

	/**
	 * The row menu's Group History, the original's handleShowHistory: the Logs tab, narrowed to what
	 * was done to this user, over as far back as the audit log reaches.
	 */
	showHistory(userId: string, displayName: string) {
		this.activeTab = 'logs';
		this.logsTargetIds = [userId];
		this.logsTargetDisplayName = displayName;
		this.logsActorIds = [];
		this.logsActorDisplayName = '';
		const range = auditLogHistoryRange();
		this.logsStartDate = range.startDate;
		this.logsEndDate = range.endDate;
		return this.getAllGroupLogs();
	}

	// ── Selection ────────────────────────────────────────────────

	toggle(row: ModMember, checked: boolean) {
		if (checked && !this.selected.has(row.userId)) this.selected.set(row.userId, row);
		else if (!checked) this.selected.delete(row.userId);
	}

	selectAll(rows: ModMember[]) {
		for (const row of rows) this.selected.set(row.userId, row);
	}

	clearSelection() {
		this.selected.clear();
	}

	async addToSelection(userId: string) {
		let member = await api.get<ModMember | undefined>(this.#path(`/members/${encodeURIComponent(userId)}`));
		if (member?.user) {
			this.selected.set(member.userId, member);
			return;
		}
		const account = vrchatAuth.ownerUserId;
		const path = `/1/users/${encodeURIComponent(userId)}`;
		const user = await getStoredOrFresh<ModUser>(path, account, { storedWithAccount: true });
		member = { ...(member ?? {}), userId: user.id, user };
		this.selected.set(member.userId, member);
	}

	/** Every usr_ id in the text, or the text itself when there are none. */
	async selectUserIds(input: string) {
		if (!input) return;
		const ids = new Set(input.match(USER_ID) ?? []);
		if (ids.size === 0) ids.add(input);
		await Promise.allSettled([...ids].map((id) => this.addToSelection(id)));
	}

	// ── Bulk actions ─────────────────────────────────────────────

	async #runBatch({ action, successMessage, errorMessage, skipSelf = true, needed, onComplete }: BatchOptions) {
		if (this.progressTotal) return;
		const me = vrchatAuth.ownerUserId;
		const users = this.selectedUsers.filter((user) => (!skipSelf || user.userId !== me) && (!needed || needed(user)));
		const count = users.length;
		const groupId = this.id;
		this.progressTotal = count;
		let completed = 0;
		for (let i = 0; i < count; i++) {
			if (this.cancelled) break;
			const user = users[i];
			this.progressCurrent = i + 1;
			try {
				await action(user, groupId);
				completed++;
			} catch (err) {
				console.error(err);
				toast.error(`${errorMessage}: ${err}`);
			}
		}
		if (this.cancelled) toast.info(m.dialog_group_member_moderation_cancelled({ count: completed, total: count }));
		else if (completed && completed < count) toast.info(m.dialog_group_member_moderation_partial({ count: completed, total: count }));
		else if (completed) toast.success(successMessage({ count: completed }));
		this.cancelled = false;
		this.progressCurrent = 0;
		this.progressTotal = 0;
		this.selected.clear();
		if (count) onComplete?.();
	}

	cancelProgress() {
		if (this.progressTotal) this.cancelled = true;
	}

	#userPath(groupId: string, userId: string, rest = '') {
		return ownPath(`/groups/${encodeURIComponent(groupId)}${rest}/${encodeURIComponent(userId)}`);
	}

	ban() {
		return this.#runBatch({
			action: (user, groupId) => api.post(this.#userPath(groupId, user.userId, '/bans')),
			successMessage: m.dialog_group_member_moderation_ban_success,
			errorMessage: m.dialog_group_member_moderation_ban_failed(),
			onComplete: () => this.getAllGroupBans()
		});
	}

	unban() {
		return this.#runBatch({
			action: (user, groupId) => api.delete(this.#userPath(groupId, user.userId, '/bans')),
			successMessage: m.dialog_group_member_moderation_unban_success,
			errorMessage: m.dialog_group_member_moderation_unban_failed(),
			onComplete: () => this.getAllGroupBans()
		});
	}

	kick() {
		return this.#runBatch({
			action: (user, groupId) => api.delete(this.#userPath(groupId, user.userId, '/members')),
			successMessage: m.dialog_group_member_moderation_kick_success,
			errorMessage: m.dialog_group_member_moderation_kick_failed(),
			// A paused load would go on from an offset the kicked members no longer fill.
			onComplete: () => this.loadAllGroupMembers({ restart: true })
		});
	}

	saveNote(note: string) {
		return this.#runBatch({
			needed: (user) => user.managerNotes !== note,
			action: (user, groupId) => api.put(this.#userPath(groupId, user.userId, '/members'), { managerNotes: note }),
			successMessage: m.dialog_group_member_moderation_save_note_success,
			errorMessage: m.dialog_group_member_moderation_save_note_failed(),
			skipSelf: false
		});
	}

	addRoles(roleIds: string[]) {
		const wanted = new Set(roleIds);
		return this.#runBatch({
			needed: (user) => roleIds.some((id) => !user.roleIds?.includes(id)),
			action: async (user, groupId) => {
				const current = new Set(user.roleIds ?? []);
				for (const roleId of [...wanted].filter((id) => !current.has(id))) {
					await api.put(`${this.#userPath(groupId, user.userId, '/members')}/roles/${encodeURIComponent(roleId)}`);
				}
			},
			successMessage: m.dialog_group_member_moderation_add_roles_success,
			errorMessage: m.dialog_group_member_moderation_add_roles_failed()
		});
	}

	removeRoles(roleIds: string[]) {
		const unwanted = new Set(roleIds);
		return this.#runBatch({
			needed: (user) => user.roleIds?.some((id) => unwanted.has(id)) ?? false,
			action: async (user, groupId) => {
				const current = new Set(user.roleIds ?? []);
				for (const roleId of [...unwanted].filter((id) => current.has(id))) {
					await api.delete(`${this.#userPath(groupId, user.userId, '/members')}/roles/${encodeURIComponent(roleId)}`);
				}
			},
			successMessage: m.dialog_group_member_moderation_remove_roles_success,
			errorMessage: m.dialog_group_member_moderation_remove_roles_failed()
		});
	}

	deleteSentInvites() {
		return this.#runBatch({
			action: (user, groupId) => api.delete(this.#userPath(groupId, user.userId, '/invites')),
			successMessage: m.dialog_group_member_moderation_delete_invites_success,
			errorMessage: m.dialog_group_member_moderation_delete_invites_failed(),
			onComplete: () => this.getAllGroupInvitesAndJoinRequests()
		});
	}

	#answer(action: 'accept' | 'reject', block: boolean, successMessage: BatchOptions['successMessage'], errorMessage: string) {
		return this.#runBatch({
			action: (user, groupId) => api.put(this.#userPath(groupId, user.userId, '/requests'), block ? { action, block: true } : { action }),
			successMessage,
			errorMessage,
			onComplete: () => this.getAllGroupInvitesAndJoinRequests()
		});
	}

	acceptJoinRequests() {
		return this.#answer('accept', false, m.dialog_group_member_moderation_accept_join_requests_success, m.dialog_group_member_moderation_accept_join_requests_failed());
	}

	rejectJoinRequests() {
		return this.#answer('reject', false, m.dialog_group_member_moderation_reject_join_requests_success, m.dialog_group_member_moderation_reject_join_requests_failed());
	}

	blockJoinRequests() {
		return this.#answer('reject', true, m.dialog_group_member_moderation_block_join_requests_success, m.dialog_group_member_moderation_block_join_requests_failed());
	}

	deleteBlockedRequests() {
		return this.#runBatch({
			action: (user, groupId) => api.delete(this.#userPath(groupId, user.userId, '/members')),
			successMessage: m.dialog_group_member_moderation_delete_blocked_requests_success,
			errorMessage: m.dialog_group_member_moderation_delete_blocked_requests_failed(),
			onComplete: () => this.getAllGroupInvitesAndJoinRequests()
		});
	}
}

export const groupModeration = new GroupModeration();

/**
 * The original's showGroupMemberModerationDialog: opens the tool in the main pop-up, starting over
 * unless the pop-up already had this group's tool, and selects the user it was opened for.
 * `inviteTab` ('sent', 'join' or 'blocked') opens it on that part of the Invites tab and loads the
 * lists, which is how the Tools count and a join request notification come in. `historyUser` opens
 * it on that user's Group History, as Moderate Group's Group History does, when the account may
 * view the audit log.
 */
export function showGroupMemberModeration(groupId: string, userId = '', inviteTab = '', historyUser: { id: string; displayName: string } | null = null) {
	if (!groupId) return;
	const M = groupModeration;
	// The original keeps the selection across groups; a selection made for another group is dropped
	// here so a bulk action can't reach users picked for a different group.
	if (M.id !== groupId) M.clearSelection();
	if (!userDialog.isOpen || M.id !== groupId) M.reset();
	// The component's effect loads the group when it mounts or its group changes. A tool already
	// showing this group gets neither, so the load is asked for here.
	const showing = M.visible && M.id === groupId;
	// The same group again: back to the invite sub-tab the user was on, as the original.
	M.inviteTabOnOpen = inviteTab || (M.id === groupId && M.activeTab === 'invites' ? M.activeInviteTab : '');
	M.id = groupId;
	M.openWithUserId = userId;
	M.historyUserOnOpen = historyUser;
	// Only an explicit invite open loads the lists; coming back keeps the rows there were.
	M.loadInvitesOnOpen = Boolean(inviteTab);
	if (M.activeTab === 'invites') M.activeTab = 'members';
	userDialog.openGroupModeration(groupId);
	if (showing) void M.loadGroup();
}
