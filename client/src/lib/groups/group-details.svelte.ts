import { accountPath, api, ApiError } from '#lib/api/client.js';
import type { Friend } from '#lib/api/types.js';
import type { GalleryImage } from '#lib/components/group/group-photos-tab.svelte';
import { DetailActions } from '#lib/helpers/detail-actions.svelte.js';
import { toastError } from '#lib/helpers/feedback.js';
import { replaceBioSymbols, sanitizeEntity } from '#lib/helpers/format.js';
import { Latest } from '#lib/helpers/latest.js';
import { isSoleGroupOwner, languageOptions, type Group, type GroupEvent, type GroupMember, type GroupPost } from '#lib/groups/group-dialog.svelte.js';
import { m } from '#lib/paraglide/messages.js';
import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
import { userDialog } from '#lib/people/user-dialog.svelte.js';
import { toast } from 'svelte-sonner';

// The group pop-up's state and commands: the original's GroupDialog (showGroupDialog and
// useGroupDialogCommands). The component renders this. A group is read on demand and per item, so it
// is not a live topic: the server says it changed (onItemChanged) and the dialog loads it again.

/** One instance of the group, as the server's details answer lists it. */
export type GroupRoom = { instanceId?: string; location: string; memberCount?: number; world?: { name?: string } };
type Details = { group: Group; instances?: { instances?: GroupRoom[] } | null; joinCount: number; lastVisit?: string };

/** The original's getAllGroupPosts reads this many to a page, and at most 50 pages. */
const POSTS_PAGE = 100;
const POSTS_PAGES = 50;

/**
 * What became of one read: it `loaded`, there is nothing for it (`absent`), or it `failed`. A failed
 * read used to look like an absent one (an empty calendar, no friends in the rooms), so the dialog
 * could not say it.
 */
export type PartStatus = 'loaded' | 'absent' | 'failed';
export type GroupParts = { details: PartStatus; friends: PartStatus; posts: PartStatus; calendar: PartStatus };
export type GroupPart = keyof GroupParts;

const noParts = (): GroupParts => ({ details: 'absent', friends: 'absent', posts: 'absent', calendar: 'absent' });

const cleanPost = (post: GroupPost): GroupPost => ({ ...post, title: replaceBioSymbols(post.title), text: replaceBioSymbols(post.text) });

export class GroupDetails {
	id = $state('');
	group = $state<Group | undefined>();
	rooms = $state<GroupRoom[]>([]);
	friends = $state<Friend[]>([]);
	joinCount = $state(0);
	lastVisit = $state<string | undefined>();
	/** Why nothing could be shown, while there is no group to show. */
	loadError = $state('');
	/** Every post, newest first, or undefined until they are read. */
	posts = $state<GroupPost[] | undefined>();
	postsError = $state('');
	calendar = $state<GroupEvent[]>([]);
	/** The Members tab fills these in; the module only clears them when another group opens. */
	members = $state<GroupMember[]>([]);
	galleryImages = $state<Record<string, GalleryImage[]>>({});
	languageNames = $state<Record<string, string>>({});
	/** Why a part's read failed, for the parts that did. */
	errors = $state<Partial<Record<GroupPart, string>>>({});
	parts = $state<GroupParts>(noParts());
	readonly actions = new DetailActions(() => this.load(this.id));

	readonly #owner: () => string;
	readonly #latest = new Latest();
	readonly #posts = new Latest();
	readonly #calendar = new Latest();

	constructor(owner: () => string) {
		this.#owner = owner;
	}

	get base(): string {
		return `${accountPath(this.#owner())}/groups/${encodeURIComponent(this.id)}`;
	}

	get inGroup(): boolean {
		return this.group?.membershipStatus === 'member';
	}

	get isOwner(): boolean {
		return !!this.group && this.group.ownerId === this.#owner();
	}

	get isBlocked(): boolean {
		return this.group?.membershipStatus === 'userblocked';
	}

	/** Shows another group: what was shown goes, and the new one loads. */
	open(id: string): void {
		this.id = id;
		this.group = undefined;
		this.posts = undefined;
		this.postsError = '';
		this.calendar = [];
		this.members = [];
		this.galleryImages = {};
		this.parts = noParts();
		this.errors = {};
		this.actions.reset();
		void this.load(id);
		void this.loadLanguages();
	}

	/** VRChat's spoken languages, once per account; the helper answers nothing when VRChat refuses. */
	async loadLanguages(): Promise<void> {
		const owner = this.#owner();
		if (!owner) return;
		const names = await languageOptions(owner);
		if (owner === this.#owner()) this.languageNames = names;
	}

	async load(id: string): Promise<void> {
		const owner = this.#owner();
		if (!owner || !id) return;
		this.id = id;
		const current = this.#latest.start();
		this.loadError = '';
		this.parts.friends = 'absent';
		delete this.errors.details;
		delete this.errors.friends;
		const path = `${accountPath(owner)}/groups/${encodeURIComponent(id)}`;
		// The friend list only places friends in the group's rooms, so its failure is a note of its own
		// and the group still shows.
		const friends = sidebarData.ensureFriends().then(
			(next) => {
				if (current()) {
					this.friends = next;
					this.parts.friends = 'loaded';
				}
			},
			(err) => {
				if (!current()) return;
				this.friends = [];
				this.parts.friends = 'failed';
				this.errors.friends = ApiError.from(err).message;
			}
		);
		try {
			const details = await api.get<Details>(`${path}/details`);
			if (!current()) return;
			// The original's sanitizeEntityJson on a group it applies, and on each of its roles.
			const group = sanitizeEntity(details.group, ['name', 'description', 'rules']);
			if (group.roles) group.roles = group.roles.map((role) => sanitizeEntity(role, ['name', 'description']));
			this.group = group;
			this.rooms = details.instances?.instances ?? [];
			this.joinCount = details.joinCount;
			this.lastVisit = details.lastVisit;
			this.parts.details = 'loaded';
			userDialog.setLabel(id, group.name);
			void this.loadPosts(id);
			void this.loadCalendar(id);
		} catch (err) {
			if (current()) {
				this.parts.details = 'failed';
				this.errors.details = ApiError.from(err).message;
				this.loadError = this.errors.details;
			}
		}
		await friends;
	}

	/** getAllGroupPosts: every page, up to 50, newest first; the first is the announcement. */
	async loadPosts(id: string): Promise<void> {
		const current = this.#posts.start();
		this.postsError = '';
		try {
			const all: GroupPost[] = [];
			let offset = 0;
			let total = Infinity;
			for (let pages = 0; offset < total && pages < POSTS_PAGES; pages++) {
				const page = await api.get<{ posts?: GroupPost[]; total?: number }>(`${accountPath(this.#owner())}/groups/${encodeURIComponent(id)}/posts`, { n: POSTS_PAGE, offset });
				const found = page.posts ?? [];
				total = Number(page.total ?? found.length);
				all.push(...found);
				offset += POSTS_PAGE;
				if (found.length === 0) break;
			}
			if (!current() || id !== this.id) return;
			this.posts = all.map(cleanPost);
			this.parts.posts = all.length ? 'loaded' : 'absent';
		} catch (err) {
			if (!current() || id !== this.id) return;
			this.posts = [];
			this.postsError = ApiError.from(err).message;
			this.parts.posts = 'failed';
			this.errors.posts = this.postsError;
		}
	}

	/** The calendar again, as the original's groupEventRevision does after an event is saved. */
	async loadCalendar(id: string): Promise<void> {
		const current = this.#calendar.start();
		try {
			const found = await api.get<GroupEvent[]>(`${accountPath(this.#owner())}/groups/${encodeURIComponent(id)}/calendar`);
			if (!current() || id !== this.id) return;
			this.calendar = found.map((e) => ({ ...e, title: replaceBioSymbols(e.title), description: replaceBioSymbols(e.description) }));
			this.parts.calendar = found.length ? 'loaded' : 'absent';
		} catch (err) {
			if (!current() || id !== this.id) return;
			this.calendar = [];
			this.parts.calendar = 'failed';
			this.errors.calendar = ApiError.from(err).message;
		}
	}

	// The commands. Each runs, says so and loads the group again; a failure shows in `actions.error`.

	/** setGroupVisibility, setGroupSubscription and setGroupEventAnnouncements. */
	setMember(change: Record<string, unknown>, done: string): void {
		void this.actions.act(() => api.put(`${this.base}/members/${encodeURIComponent(this.#owner())}`, change), done);
	}

	setVisibility(visibility: string): void {
		this.setMember({ visibility }, m.message_group_visibility_updated());
	}

	setSubscribed(subscribed: boolean): void {
		this.setMember({ isSubscribedToAnnouncements: subscribed }, m.message_group_subscription_updated());
	}

	setEventAnnouncements(subscribed: boolean): void {
		this.setMember({ isSubscribedToEventAnnouncements: subscribed }, m.message_group_event_announcement_updated());
	}

	setRepresenting(isRepresenting: boolean): void {
		void this.actions.act(() => api.put(`${this.base}/representation`, { isRepresenting }));
	}

	cancelJoinRequest(): void {
		void this.actions.act(() => api.delete(`${this.base}/request`));
	}

	/** joinGroup: the toast follows the membership VRChat reports back. */
	join(): void {
		void this.actions.act(async () => {
			const joined = await api.post<{ membershipStatus?: string | null }>(`${this.base}/join`);
			if (joined?.membershipStatus === 'member') toast.success(m.message_group_joined());
			else if (joined?.membershipStatus === 'requested') toast.success(m.message_group_join_request_sent());
		});
	}

	/** leaveGroupPrompt: the sole owner deletes the group instead, which closes the pop-up. */
	leave(): void {
		if (!this.group) return;
		const owner = this.#owner();
		const deleting = isSoleGroupOwner(this.group, owner);
		const name = this.group.name ?? '';
		this.actions.confirming = {
			get description() {
				return deleting ? m.confirm_delete_group({ name }) : m.confirm_leave_group();
			},
			destructive: true,
			run: () => (deleting ? this.actions.act(() => api.delete(this.base), undefined, false).then((ok) => ok && userDialog.close()) : this.actions.act(() => api.post(`${this.base}/leave`)))
		};
	}

	/** The original's Cancel Group Transfer command: confirm, DELETE the transfer, say so. The reload shows the group without its target. */
	cancelTransfer(): void {
		this.actions.confirming = {
			get description() {
				return m.confirm_cancel_group_transfer();
			},
			run: () => this.actions.act(() => api.delete(`${this.base}/transfer`), m.message_group_transfer_cancelled())
		};
	}

	block(): void {
		this.actions.confirming = {
			get description() {
				return m.confirm_block_group();
			},
			destructive: true,
			run: () => this.actions.act(() => api.post(`${this.base}/block`))
		};
	}

	unblock(): void {
		this.actions.confirming = {
			get description() {
				return m.confirm_unblock_group();
			},
			run: () => this.actions.act(() => api.delete(`${this.base}/membership`))
		};
	}

	async followEvent(event: GroupEvent): Promise<void> {
		try {
			const updated = await api.post<GroupEvent>(accountPath(this.#owner(), `/calendar/${encodeURIComponent(event.ownerId)}/${encodeURIComponent(event.id)}/follow`), {
				isFollowing: !event.userInterest?.isFollowing
			});
			this.calendar = this.calendar.map((e) => (e.id === updated.id ? { ...e, ...updated } : e));
		} catch (err) {
			toastError(err);
		}
	}

	/** handleGroupPost: an edited post is replaced, a new one goes first. */
	postSaved(saved: GroupPost): void {
		const next = cleanPost(saved);
		const list = this.posts ?? [];
		this.posts = list.some((p) => p.id === next.id) ? list.map((p) => (p.id === next.id ? { ...p, ...next } : p)) : [next, ...list];
	}

	/** confirmDeleteGroupPost. */
	deletePost(post: GroupPost): void {
		this.actions.confirming = {
			get description() {
				return m.confirm_delete_post();
			},
			destructive: true,
			run: () =>
				this.actions.act(() => api.delete(`${accountPath(this.#owner())}/groups/${encodeURIComponent(post.groupId)}/posts/${encodeURIComponent(post.id)}`), undefined, false).then((ok) => {
					if (ok && post.groupId === this.id) this.posts = (this.posts ?? []).filter((p) => p.id !== post.id);
				})
		};
	}
}
