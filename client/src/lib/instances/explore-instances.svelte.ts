import { accountPath, api } from '#lib/api/client.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { toastError } from '#lib/helpers/feedback.js';
import {
	applyPage,
	contentQuery,
	isInstanceShelf,
	pickActiveShelf,
	replaceEvent,
	shapeShelves,
	type DiscoverShelf,
	type ShelfEntry,
	type ShelfPage
} from './explore-instances.js';

// The original's useExploreInstances (upstream 0ab47294): VRChat's discover shelves, read when the
// page is first opened, and a shelf's content, read when its tab is first chosen and again on
// Refresh or Load more. Nothing here is live data: each read is one request the user asked for.
//
// The original keeps this per view, and its views are kept alive, so the page asks once a session.
// Here it is one store for the page and its dashboard panels, so they share what was read instead
// of each asking VRChat again.
class ExploreInstances {
	shelves = $state<ShelfEntry[]>([]);
	isLoading = $state(false);
	hasLoaded = $state(false);
	activeShelfId = $state('');
	/** The account the shelves were read as: another account's are not shown to this one. */
	#account = '';

	readonly activeShelf = $derived(this.shelves.find((entry) => entry.shelf.id === this.activeShelfId));
	readonly instanceShelves = $derived(this.shelves.filter(isInstanceShelf));
	readonly eventShelves = $derived(this.shelves.filter((entry) => !isInstanceShelf(entry)));
	readonly isEventShelfActive = $derived(!!this.activeShelf && !isInstanceShelf(this.activeShelf));

	/** The original's ensureLoaded: the shelves are read once, and again only after a read that failed. */
	ensureLoaded(): void {
		const account = vrchatAuth.ownerUserId ?? '';
		if (account !== this.#account) {
			this.#account = account;
			this.shelves = [];
			this.hasLoaded = false;
			this.isLoading = false;
			this.activeShelfId = '';
		}
		if (account && !this.hasLoaded && !this.isLoading) void this.loadShelves();
	}

	async loadShelves(): Promise<void> {
		const account = this.#account || (this.#account = vrchatAuth.ownerUserId ?? '');
		if (!account) return;
		this.isLoading = true;
		try {
			const json = await api.get<DiscoverShelf[]>(accountPath(account, '/explore/shelves'));
			if (account !== this.#account) return;
			this.shelves = shapeShelves(json);
			this.hasLoaded = true;
			this.selectShelf(pickActiveShelf(this.shelves, this.activeShelfId));
		} catch (err) {
			// The original leaves this to its global handler; here the page says why it is empty.
			if (account === this.#account) toastError(err);
		} finally {
			if (account === this.#account) this.isLoading = false;
		}
	}

	/** Opens a shelf; its content is read the first time only. */
	selectShelf(shelfId: string): void {
		this.activeShelfId = shelfId;
		const entry = this.shelves.find((item) => item.shelf.id === shelfId);
		if (entry && !entry.hasLoaded && !entry.isLoading) void this.loadShelfContent(entry);
	}

	/** One page of a shelf: the first (a first load or Refresh), or with `append` the next one after what is shown. */
	async loadShelfContent(entry: ShelfEntry, { append = false }: { append?: boolean } = {}): Promise<void> {
		const account = this.#account;
		entry.hasLoaded = true;
		entry.isLoading = true;
		entry.error = false;
		try {
			const page = await api.get<ShelfPage>(accountPath(account, `/explore/shelves/${encodeURIComponent(entry.shelf.id)}/content`), contentQuery(entry, append));
			const next = applyPage(entry, page, append);
			entry.items = next.items;
			entry.nextCursor = next.nextCursor;
		} catch (err) {
			console.error(`Failed to load explore shelf ${entry.shelf.id}`, err);
			entry.error = true;
		} finally {
			entry.isLoading = false;
		}
	}

	/** The original's refresh: the open shelf's first page again, or the shelves when none is open. */
	refresh(): void {
		if (this.activeShelf) void this.loadShelfContent(this.activeShelf);
		else void this.loadShelves();
	}

	updateEvent(entry: ShelfEntry, event: { id: string }): void {
		entry.items = replaceEvent(entry.items, event);
	}

	/**
	 * Follows or stops following an event of a shelf, and shows it as VRChat then has it: the
	 * original's card does the request and its page the update (updateFollowingCalendarData).
	 */
	async followEvent(entry: ShelfEntry, event: { id: string; ownerId: string; userInterest?: { isFollowing: boolean } | null }): Promise<void> {
		try {
			const path = accountPath(this.#account, `/calendar/${encodeURIComponent(event.ownerId)}/${encodeURIComponent(event.id)}/follow`);
			this.updateEvent(entry, await api.post<{ id: string }>(path, { isFollowing: !event.userInterest?.isFollowing }));
		} catch (err) {
			toastError(err);
		}
	}
}

export const exploreInstances = new ExploreInstances();
