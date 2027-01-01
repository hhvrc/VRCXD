import { api } from '#lib/api/client.js';
import { ownPath } from '#lib/api/vrchat-auth.svelte.js';
import { toastError } from '#lib/helpers/feedback.js';
import { hasPermission } from '#lib/groups/group-dialog.svelte.js';
import { hasModerationPermission } from '#lib/groups/group-moderation.svelte.js';

// The original's GroupModerationDialog (Tools > Group > Group Moderation): the groups the account
// can moderate, and for those whose invites it manages, how many join requests wait. The original
// reads the groups from its group store; here they come with the account's permissions from the
// instance options, as the Moderate Group Member dialog reads them.

export type ModerationToolGroup = { id: string; name: string; iconUrl?: string | null; permissions: string[] };

/** One page of join requests is read per group; a full one shows as "100+", as the original's JOIN_REQUEST_CAP. */
export const JOIN_REQUEST_CAP = 100;

/** What a group's count shows for a page of that many join requests. */
export function joinRequestCount(length: number): number | string {
	return length >= JOIN_REQUEST_CAP ? `${JOIN_REQUEST_CAP}+` : length;
}

/** The search box: the groups whose name holds the text, in any case; all of them when it is blank. */
export function filterModerationGroups<T extends { name?: string | null }>(groups: T[], search: string): T[] {
	const q = search.trim().toLowerCase();
	return q ? groups.filter((group) => group.name?.toLowerCase().includes(q)) : groups;
}

export class GroupModerationTool {
	groups = $state<ModerationToolGroup[]>([]);
	/** Join requests waiting per group id; a group whose invites the account can't manage has none. */
	counts = $state<Record<string, number | string>>({});
	search = $state('');
	loading = $state(false);
	/** The dialog is showing; the counting stops when it closes. */
	visible = false;
	#request = 0;

	get filtered(): ModerationToolGroup[] {
		return filterModerationGroups(this.groups, this.search);
	}

	/** The dialog opened: the groups this account can moderate, then their counts. */
	async open() {
		this.visible = true;
		const request = ++this.#request;
		this.counts = {};
		this.loading = true;
		try {
			const data = await api.get<{ groups: ModerationToolGroup[] }>(ownPath('/instances/options'));
			if (request !== this.#request) return;
			this.groups = data.groups.filter((group) => hasModerationPermission(group.permissions));
		} catch (err) {
			if (request === this.#request) {
				this.loading = false;
				toastError(err);
			}
			return;
		}
		await this.loadCounts();
	}

	close() {
		this.visible = false;
	}

	/** The refresh button, and every open: counts each group's join requests, newest load wins. */
	async loadCounts() {
		const request = ++this.#request;
		this.counts = {};
		this.loading = true;
		let failure: unknown;
		try {
			// One at a time on purpose, as the original: an account can moderate many groups, and
			// these requests are not paced.
			for (const group of this.groups) {
				if (!this.visible) break;
				if (!hasPermission(group.permissions, 'group-invites-manage')) continue;
				let found: unknown[] | undefined;
				try {
					found = await api.get<unknown[]>(ownPath(`/groups/${encodeURIComponent(group.id)}/requests`), { n: JOIN_REQUEST_CAP, offset: 0, blocked: false });
				} catch (err) {
					// The group shows no count, as in the original, and the first failure is reported below.
					failure ??= err;
				}
				if (request !== this.#request) return;
				if (found) this.counts[group.id] = joinRequestCount(found.length);
			}
			if (failure) toastError(failure);
		} finally {
			if (request === this.#request) this.loading = false;
		}
	}
}

export const groupModerationTool = new GroupModerationTool();
