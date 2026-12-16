import { sleep } from '#lib/helpers/time.js';
import { api } from '#lib/api/client.js';
import { mergeGroupMemberSearchResults } from '#lib/groups/group-dialog.svelte.js';
import { MemberLoadAll } from '#lib/groups/member-load-all.svelte.js';

// The member paging and search the original carries twice, in the group dialog's useGroupMembers and
// the moderation tool's useGroupModerationData: pages of 100 in the chosen sort and role, the
// account's own row not shown twice, VRChat's name search with the loaded members it misses, and up
// to ten more pages read, a second apart, while a search has found nothing. The group pop-up's
// Members tab and the moderation tool's each keep one.

export type PagedMember = { userId: string; user?: { displayName: string } | null };

export type GroupMemberPagerHost = {
	/** The group's path, `.../groups/{id}`; the members are under it. */
	base: () => string;
	groupId: () => string;
	ownerId: () => string;
	/** The list is on screen; the search's extra pages and load all stop when it goes. */
	isOpen: () => boolean;
	/** The list's loading flag, which the moderation tool shares with its other tables. */
	isLoading: () => boolean;
	setLoading: (loading: boolean) => void;
	/** Starts the list over, the account's own row first: load all's restart. */
	restart: () => Promise<unknown>;
	/** A page failed; `searching` when it was one the search read. The list is then done. */
	onError: (err: unknown, searching: boolean) => void;
};

export const MEMBER_PAGE = 100;
/** How many more pages a search that found nothing reads. */
export const SEARCH_MAX_PAGES = 10;
/** The search waits this long after the last key. */
export const SEARCH_DELAY_MS = 200;

export class GroupMemberPager<T extends PagedMember> {
	/** The members read so far, in the order they came. */
	loaded = $state.raw<T[]>([]);
	/** What the search found, with the loaded members whose name matches. */
	results = $state.raw<T[]>([]);
	search = $state('');
	/** The last page has been read. */
	done = $state(false);

	readonly loadAll: MemberLoadAll;

	#host: GroupMemberPagerHost;
	/**
	 * The moderation tool shows one table: every page read sets it to the loaded members, as the
	 * original's tables.members.data. The pop-up's tab shows the loaded members and the results apart.
	 */
	#pagesAreResults: boolean;
	#params = { groupId: '', offset: 0, sort: 'joinedAt:desc', roleId: undefined as string | undefined };
	#searchRequest = 0;
	#searchTimer: ReturnType<typeof setTimeout> | undefined;

	constructor(host: GroupMemberPagerHost, options: { pagesAreResults?: boolean } = {}) {
		this.#host = host;
		this.#pagesAreResults = options.pagesAreResults ?? false;
		this.loadAll = new MemberLoadAll({
			isLoading: host.isLoading,
			setLoading: host.setLoading,
			isDone: () => this.done,
			isOpen: host.isOpen,
			restart: host.restart,
			loadMore: () => this.loadMore()
		});
	}

	/**
	 * Starts the list over in this sort and role ("Users With No Role" is an empty role, sent as
	 * none, as the original drops it). It ends a running load of every page.
	 */
	restart(sort: string, roleId: string | null) {
		this.loadAll.reset();
		this.loaded = [];
		this.done = false;
		this.#params = { groupId: this.#host.groupId(), offset: 0, sort, roleId: roleId || undefined };
	}

	/** The list closed: a running load of every page and a waiting search end. */
	stop() {
		this.loadAll.reset();
		this.#searchRequest += 1;
		clearTimeout(this.#searchTimer);
	}

	/** Another group: nothing kept, nothing running. */
	clear() {
		this.stop();
		this.loaded = [];
		this.results = [];
		this.done = false;
		this.search = '';
	}

	/** The next page. Reading one clears the search unless the search asked for it. */
	async loadMore(preserveSearch = false) {
		const host = this.#host;
		if (this.done || host.isLoading()) return;
		const params = this.#params;
		if (!preserveSearch) this.search = '';
		host.setLoading(true);
		let page: T[];
		try {
			page = await api.get<T[]>(`${host.base()}/members`, { n: MEMBER_PAGE, offset: params.offset, sort: params.sort, roleId: params.roleId });
		} catch (err) {
			this.done = true;
			host.onError(err, preserveSearch);
			return;
		} finally {
			host.setLoading(false);
		}
		if (params.groupId !== host.groupId()) return;
		const me = host.ownerId();
		let current = this.loaded;
		if (page.some((item) => item.userId === me) && current[0]?.userId === me) current = current.slice(1);
		if (page.length < MEMBER_PAGE) this.done = true;
		this.loaded = [...current, ...page];
		if (this.#pagesAreResults && !preserveSearch) this.results = [...this.loaded];
		params.offset += MEMBER_PAGE;
	}

	/** Typing in the search: under three characters shows nothing, otherwise it searches after 200 ms. */
	onSearch() {
		this.#searchRequest += 1;
		clearTimeout(this.#searchTimer);
		if (this.search.length < 3) {
			this.results = [];
			this.#host.setLoading(false);
			return;
		}
		this.#searchTimer = setTimeout(() => this.#searchNow(), SEARCH_DELAY_MS);
	}

	async #searchNow() {
		const host = this.#host;
		const groupId = host.groupId();
		const query = this.search;
		const request = this.#searchRequest;
		this.results = [];
		if (query.length < 3) {
			host.setLoading(false);
			return;
		}
		host.setLoading(true);
		try {
			const found = await api.get<{ results: T[] }>(`${host.base()}/members/search`, { query, n: MEMBER_PAGE, offset: 0 });
			if (request !== this.#searchRequest || groupId !== host.groupId() || query !== this.search) return;
			this.results = mergeGroupMemberSearchResults(found.results, this.loaded, query);
			await this.#loadRemaining(request, query);
		} catch (err) {
			// The original shows nothing when the search fails.
			console.error('Group member search failed', err);
		} finally {
			if (request === this.#searchRequest) host.setLoading(false);
		}
	}

	/** The search index can miss recent joins: page through the members until one turns up. */
	async #loadRemaining(request: number, query: string) {
		const host = this.#host;
		const groupId = host.groupId();
		const stale = () => !host.isOpen() || request !== this.#searchRequest || query !== this.search || this.done;
		for (let page = 0; page < SEARCH_MAX_PAGES; ++page) {
			if (this.results.length || this.#params.groupId !== groupId || stale()) return;
			host.setLoading(true);
			await sleep(1000);
			host.setLoading(false);
			if (stale()) return;
			await this.loadMore(true);
			if (request !== this.#searchRequest || query !== this.search) return;
			this.results = mergeGroupMemberSearchResults(this.results, this.loaded, query);
		}
	}
}
