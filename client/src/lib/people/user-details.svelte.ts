import { accountPath, api, ApiError } from '#lib/api/client.js';
import type { Friend, Instance, Memo, PlayerModeration, User, UserBadge, UserHistory } from '#lib/api/types.js';
import { AVATAR_HIDE, readLocalModerations, setLocalModeration } from '#lib/agent/agent.js';
import { agentCan } from '#lib/agent/desktop.svelte.js';
import { lookupAvatar, openAvatarFromImage, type AvatarLookup } from '#lib/content/avatar-lookup.js';
import { DetailActions } from '#lib/helpers/detail-actions.svelte.js';
import { toastError } from '#lib/helpers/feedback.js';
import { replaceBioSymbols } from '#lib/helpers/format.js';
import { Latest } from '#lib/helpers/latest.js';
import { noteInstance } from '#lib/instances/instance-launch.svelte.js';
import { parseLocation } from '#lib/instances/location.js';
import { m } from '#lib/paraglide/messages.js';
import { announceUserDialog } from '#lib/people/custom-tags.svelte.js';
import { requestInvite, sendBoop, sendInvite as postInvite } from '#lib/people/invites-api.js';
import { acceptFriendRequest, cancelFriendRequest, declineFriendRequest, sendFriendRequest, unfriend } from '#lib/people/friends-api.js';
import { showsMutualFriends } from '#lib/people/mutual-friends.js';
import { forgetPlayerModerations, playerModerations } from '#lib/people/player-moderations.js';
import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
import { userDialog } from '#lib/people/user-dialog.svelte.js';
import type { Together } from '#lib/components/details/user/user-info-tab.svelte';
import type { PublicProfile } from '#lib/settings/profile-theme.js';
import { toast } from 'svelte-sonner';

// The user pop-up's state and commands: the original's UserDialog (showUserDialog and
// useUserDialogCommands). The component renders this; the tabs' own state is UserTabs. A user is
// read on demand and per item, so it is not a live topic: the server says it changed
// (onItemChanged) and the dialog loads it again.

export type Relationship = { isFriend: boolean; incomingRequest: boolean; outgoingRequest: boolean; note: string };

/**
 * What became of one read: it `loaded`, there is nothing for it (`absent`: the server answered
 * "not found", or there was nothing to ask), or it `failed`. A failed read used to look like an
 * absent one, so the dialog could not say it.
 */
export type PartStatus = 'loaded' | 'absent' | 'failed';
const PARTS = ['history', 'friends', 'moderations', 'relationship', 'self', 'memo', 'profile', 'together', 'mutuals', 'instance', 'world', 'iconAvatar'] as const;
export type UserPart = 'user' | 'local' | (typeof PARTS)[number];
export type UserParts = Record<UserPart, PartStatus>;

const noParts = (): UserParts => ({ user: 'absent', local: 'absent', history: 'absent', friends: 'absent', moderations: 'absent', relationship: 'absent', self: 'absent', memo: 'absent', profile: 'absent', together: 'absent', mutuals: 'absent', instance: 'absent', world: 'absent', iconAvatar: 'absent' });

export class UserDetails {
	id = $state('');
	user = $state<User | undefined>();
	history = $state<UserHistory | undefined>();
	memo = $state('');
	friend = $state<Friend | undefined>();
	friendNumbers = $state(new Map<string, number>());
	moderations = $state<PlayerModeration[]>([]);
	/** VRChat's own show/hide avatar list on the PC (LocalPlayerModerations): 4 hidden, 5 shown, 0 neither. */
	localAvatar = $state(0);
	instance = $state<Instance | undefined>();
	worldThumbnail = $state<string | undefined>();
	relationship = $state<Relationship | undefined>();
	ownLocation = $state('');
	mutualCounts = $state<{ friends: number; groups: number } | undefined>();
	together = $state<Together | undefined>();
	/** Avatar Info: someone else's profile icon stands in for their avatar when it is an avatar's image. */
	iconAvatar = $state<{ url: string; lookup: AvatarLookup } | undefined>();
	/** Why nothing could be shown, while there is no user to show. */
	loadError = $state('');
	/** Why a part's read failed, for the parts that did. */
	errors = $state<Partial<Record<UserPart, string>>>({});
	parts = $state<UserParts>(noParts());
	// The note and memo editor.
	editingMemo = $state(false);
	draftMemo = $state('');
	draftNote = $state('');
	saving = $state('');
	// Nothing reloads after a command here: the ones that change what is shown load it themselves.
	readonly actions = new DetailActions(async () => {});

	readonly #owner: () => string;
	readonly #userLoaded: (id: string) => void;
	readonly #latest = new Latest();
	readonly #local = new Latest();

	/** `userLoaded` runs once a user is shown, for what the component keeps beside this (the groups tab). */
	constructor(owner: () => string, userLoaded: (id: string) => void = () => {}) {
		this.#owner = owner;
		this.#userLoaded = userLoaded;
	}

	get isSelf(): boolean {
		return !!this.id && this.id === this.#owner();
	}

	get isFriend(): boolean {
		return this.relationship?.isFriend ?? !!this.friend;
	}

	get note(): string {
		return this.relationship?.note ?? '';
	}

	get canInvite(): boolean {
		return !!this.ownLocation && parseLocation(this.ownLocation).isRealInstance;
	}

	hasModeration(type: string): boolean {
		return this.moderations.some((item) => item.type === type);
	}

	get #userPath(): string {
		return `/1/users/${encodeURIComponent(this.id)}`;
	}

	get #ownPath(): string {
		return accountPath(this.#owner());
	}

	/** Shows another user: what was shown goes, and the new one loads. */
	open(id: string): void {
		this.id = id;
		this.user = undefined;
		this.history = undefined;
		this.friend = undefined;
		this.moderations = [];
		this.localAvatar = 0;
		this.instance = undefined;
		this.worldThumbnail = undefined;
		this.together = undefined;
		this.mutualCounts = undefined;
		this.relationship = undefined;
		this.iconAvatar = undefined;
		this.memo = '';
		this.parts = noParts();
		this.errors = {};
		this.actions.reset();
		void this.loadLocalAvatar(id);
		void this.load(id);
		announceUserDialog(this.#owner(), id);
	}

	// A part that is not there (the server answers 404) is absent; anything else wrong is failed.
	#fill<T>(current: () => boolean, part: UserPart, read: Promise<T>, show: (value: T) => PartStatus, onFail: () => void = () => {}): Promise<void> {
		return read.then(
			(value) => {
				if (current()) this.parts[part] = show(value);
			},
			(err) => {
				if (!current()) return;
				onFail();
				const error = ApiError.from(err);
				if (error.status === 404) {
					this.parts[part] = 'absent';
					return;
				}
				this.parts[part] = 'failed';
				this.errors[part] = error.message;
			}
		);
	}

	async load(id: string, refresh = false): Promise<void> {
		const owner = this.#owner();
		if (!owner || !id) return;
		this.id = id;
		const current = this.#latest.start();
		this.loadError = '';
		for (const part of ['user', ...PARTS] as const) {
			this.parts[part] = 'absent';
			delete this.errors[part];
		}
		const userRead = api.get<User>(`/1/users/${encodeURIComponent(id)}`, { refresh, account: owner });
		// The relationship carries the note, which a refresh of the user stores first; an open reads
		// what is stored and asks for both at once.
		const relationshipRead = (refresh ? Promise.allSettled([userRead]) : Promise.resolve()).then(() =>
			api.get<Relationship>(`${accountPath(owner)}/users/${encodeURIComponent(id)}/relationship`)
		);
		// Every other part goes out at once and fills in when it answers; the user shows as soon as it is in.
		const others: Promise<void>[] = [
			this.#fill(current, 'history', api.get<UserHistory>(`/1/users/${encodeURIComponent(id)}/history`), (next) => ((this.history = next), next ? 'loaded' : 'absent')),
			// The shared friend list and moderations, not a copy per profile opened.
			this.#fill(current, 'friends', sidebarData.ensureFriends(), (friends) => {
				this.friend = friends.find((f) => f.userId === id);
				this.friendNumbers = new Map(friends.map((f) => [f.userId, f.friendNumber]));
				return 'loaded';
			}),
			this.#fill(current, 'moderations', playerModerations(refresh ? 0 : undefined), (mods) => {
				this.moderations = mods.filter((item) => item.targetUserId === id);
				return 'loaded';
			}),
			this.#fill(current, 'relationship', relationshipRead, (next) => ((this.relationship = next), next ? 'loaded' : 'absent')),
			this.#fill(current, 'self', api.get<User>(`/1/users/${encodeURIComponent(owner)}`, { account: owner }), (own) => ((this.ownLocation = own?.location ?? ''), 'loaded'), () => (this.ownLocation = '')),
			this.#fill(
				current,
				'memo',
				api.get<Memo>(`/1/users/${encodeURIComponent(id)}/memo`).then((item) => item.memo),
				(next) => ((this.memo = next ?? ''), next ? 'loaded' : 'absent'),
				() => (this.memo = '')
			)
		];
		try {
			const user = await userRead;
			if (current()) {
				this.user = user;
				this.parts.user = 'loaded';
				userDialog.setLabel(id, user.displayName);
				others.push(this.#loadInstance(current, user), this.#loadMutualCounts(current, id), this.#loadTogether(current, id), this.#loadProfile(current, id), this.#loadIconAvatar(current, id, user));
				this.#userLoaded(id);
			}
		} catch (err) {
			if (current()) {
				const error = ApiError.from(err);
				this.parts.user = 'failed';
				this.errors.user = error.message;
				this.loadError = error.type === 'User.NotFound' ? 'The server has never seen this user. Refresh to fetch them from VRChat.' : error.message;
				this.user = undefined;
			}
		}
		await Promise.all(others);
	}

	/** Reads again from VRChat, as the original's Refresh does. */
	refresh(): Promise<void> {
		this.actions.error = '';
		return this.load(this.id, true);
	}

	/** The original's updateUserDialogProfile: the profile theme and background, live from VRChat. */
	#loadProfile(current: () => boolean, id: string): Promise<void> {
		return this.#fill(
			current,
			'profile',
			api.get<PublicProfile | null>(`${accountPath(this.#owner())}/users/${encodeURIComponent(id)}/public-profile`),
			(profile) => (userDialog.setProfile(id, profile ?? {}), profile ? 'loaded' : 'absent'),
			// A profile that could not be read still stands for "no theme", as when none was found.
			() => userDialog.setProfile(id, {})
		);
	}

	/** A reload keeps showing what it had until the answer is in; open clears it for another user. */
	#loadTogether(current: () => boolean, id: string): Promise<void> {
		const owner = this.#owner();
		if (!owner) return Promise.resolve();
		return this.#fill(current, 'together', api.get<Together>(`${accountPath(owner)}/users/${encodeURIComponent(id)}/together`), (totals) => ((this.together = totals), totals ? 'loaded' : 'absent'));
	}

	/** The original asks for the shared friend and group counts of anyone but yourself, unless your account hides its shared connections. */
	#loadMutualCounts(current: () => boolean, id: string): Promise<void> {
		const owner = this.#owner();
		if (!owner || id === owner) return Promise.resolve();
		const read = (async () => {
			if (!sidebarData.me) await sidebarData.loadMe();
			if (!showsMutualFriends(id, owner, sidebarData.me)) return undefined;
			return api.get<{ friends: number; groups: number }>(`${accountPath(owner)}/users/${encodeURIComponent(id)}/mutual-counts`);
		})();
		return this.#fill(current, 'mutuals', read, (counts) => ((this.mutualCounts = counts), counts ? 'loaded' : 'absent'));
	}

	async #loadInstance(current: () => boolean, user: User): Promise<void> {
		const location = user.location;
		if (user.state !== 'online' || !location || !parseLocation(location).isRealInstance) {
			this.instance = undefined;
			this.worldThumbnail = undefined;
			return;
		}
		await Promise.all([
			this.#fill(current, 'instance', api.get<Instance>(`/1/instances/${encodeURIComponent(location)}`).then(noteInstance), (next) => ((this.instance = next), next ? 'loaded' : 'absent'), () => (this.instance = undefined)),
			this.#fill(
				current,
				'world',
				api.get<{ thumbnailImageUrl?: string }>(`/1/worlds/${encodeURIComponent(location.split(':')[0])}`),
				(world) => ((this.worldThumbnail = world?.thumbnailImageUrl), world?.thumbnailImageUrl ? 'loaded' : 'absent'),
				() => (this.worldThumbnail = undefined)
			)
		]);
	}

	/** Avatar Info: someone else's profile icon stands in for their avatar when it is an avatar's image. */
	async #loadIconAvatar(current: () => boolean, id: string, user: User): Promise<void> {
		const url = this.isSelf ? undefined : user.iconUrl;
		if (!url) {
			this.iconAvatar = undefined;
			return;
		}
		await this.#fill(current, 'iconAvatar', lookupAvatar(url, id), (lookup) => ((this.iconAvatar = { url, lookup }), 'loaded'), () => (this.iconAvatar = undefined));
	}

	/** VRChat's own list on the PC, through the agent, when the agent can read it. */
	async loadLocalAvatar(id: string): Promise<void> {
		if (!agentCan('local_moderations')) return;
		const current = this.#local.start();
		try {
			const list = await readLocalModerations();
			if (!current() || id !== this.id) return;
			this.localAvatar = list?.[id] ?? 0;
			this.parts.local = list ? 'loaded' : 'absent';
		} catch (err) {
			if (!current() || id !== this.id) return;
			this.parts.local = 'failed';
			this.errors.local = ApiError.from(err).message;
		}
	}

	// The commands.

	/** The original's resetHome: clears the account's home world after a confirm. */
	resetHome(): void {
		const owner = this.#owner();
		if (!owner) return;
		this.actions.confirming = {
			command: m.dialog_user_actions_reset_home(),
			get title() {
				return m.dialog_user_note_memo_confirm();
			},
			run: () =>
				this.actions.act(async () => {
					await api.delete(accountPath(owner, '/home'));
					await sidebarData.loadMe();
				}, m.message_user_home_reset())
		};
	}

	/** The original's setPlayerModeration: Hide and Show Avatar toggle, through the PC's agent. */
	async setLocalAvatar(type: number): Promise<void> {
		const id = this.id;
		const next = this.localAvatar === type ? 0 : type;
		try {
			await setLocalModeration(id, next);
			if (id === this.id) this.localAvatar = next;
		} catch {
			toast.error(m.message_avatar_change_moderation_failed());
		}
	}

	get avatarHidden(): boolean {
		return this.hasModeration('hideAvatar') || this.localAvatar === AVATAR_HIDE;
	}

	/** Turning a moderation on is destructive and is asked first, as the original's confirm. */
	moderate(type: string, label: string, on: boolean): void {
		this.actions.confirming = {
			command: label,
			get title() {
				return m.dialog_user_note_memo_confirm();
			},
			destructive: !on,
			run: () => this.actions.act(() => this.#setModeration(type, !on), m.message_user_moderated())
		};
	}

	async #setModeration(type: string, on: boolean): Promise<void> {
		const owner = this.#owner();
		const id = this.id;
		const current = () => owner === this.#owner() && id === this.id;
		const path = `${accountPath(owner)}/moderations/${encodeURIComponent(id)}/${type}`;
		if (on) await api.post(path);
		else await api.delete(path);
		forgetPlayerModerations(owner);
		if (!current()) return;
		const mods = await playerModerations();
		if (current()) this.moderations = mods.filter((item) => item.targetUserId === id);
	}

	async sendInvite(messageSlot?: number, photo?: Blob | null): Promise<void> {
		// The world's name is only for the invite's text; an instance VRChat will not describe still gets the invite.
		let worldName = '';
		try {
			worldName = (await api.get<Instance>(`/1/instances/${encodeURIComponent(this.ownLocation)}`)).worldName ?? '';
		} catch {
			worldName = '';
		}
		await postInvite(this.id, this.ownLocation, worldName, { messageSlot, photo });
	}

	sendRequestInvite(requestSlot: number, photo: Blob | null): Promise<unknown> {
		return requestInvite(this.id, { requestSlot, photo });
	}

	/** The menu's Invite and Request Invite, without a message. */
	invite(): void {
		void this.actions.act(() => this.sendInvite(), m.message_invite_sent());
	}

	requestInviteNow(): void {
		void this.actions.act(() => requestInvite(this.id), m.message_user_request_invite_sent());
	}

	boop(emoji?: string | null): void {
		void this.actions.act(() => sendBoop(this.id, emoji), m.message_boop_sent());
	}

	async #friendAction(action: 'send' | 'cancel' | 'unfriend' | 'accept' | 'decline'): Promise<void> {
		if (action === 'send') await sendFriendRequest(this.id);
		else if (action === 'cancel') await cancelFriendRequest(this.id);
		else if (action === 'accept') await acceptFriendRequest(this.id);
		else if (action === 'decline') await declineFriendRequest(this.id);
		else await unfriend(this.id);
		await this.load(this.id, true);
	}

	/** Accept, decline, cancel and send a friend request: asked first, then the user loads again. */
	confirmFriendAction(command: string, action: 'send' | 'cancel' | 'accept' | 'decline'): void {
		this.actions.confirm(command, () => this.#friendAction(action));
	}

	confirmUnfriend(): void {
		this.actions.confirming = {
			command: m.dialog_user_actions_unfriend(),
			get title() {
				return m.dialog_user_note_memo_confirm();
			},
			destructive: true,
			run: () => this.actions.act(() => this.#friendAction('unfriend'), m.dialog_user_actions_unfriend_success_msg())
		};
	}

	editNoteAndMemo(): void {
		this.draftNote = this.note;
		this.draftMemo = this.memo;
		this.editingMemo = true;
	}

	async saveNoteAndMemo(): Promise<void> {
		this.saving = 'memo';
		this.actions.error = '';
		try {
			if (this.draftMemo !== this.memo) {
				if (this.draftMemo.trim()) await api.put(`${this.#userPath}/memo`, { memo: this.draftMemo });
				else await api.delete(`${this.#userPath}/memo`);
				this.memo = this.draftMemo;
			}
			if (this.draftNote !== this.note) {
				await api.put(`${this.#ownPath}/user-notes/${encodeURIComponent(this.id)}`, { note: this.draftNote });
				// The original's handleNoteChange shows the saved note through replaceBioSymbols, as the server stores it.
				if (this.relationship) this.relationship.note = replaceBioSymbols(this.draftNote);
			}
			this.editingMemo = false;
		} catch (err) {
			this.actions.error = ApiError.from(err).message;
		} finally {
			this.saving = '';
		}
	}

	/** The original's toggleBadgeVisibility and toggleBadgeShowcased: hiding a badge takes it out of the showcase and showcasing one shows it. */
	async updateBadge(badge: UserBadge, change: { hidden?: boolean; showcased?: boolean }): Promise<void> {
		let hidden = change.hidden ?? !!badge.hidden;
		let showcased = change.showcased ?? badge.showcased;
		if (change.hidden) showcased = false;
		if (change.showcased) hidden = false;
		try {
			const updated = await api.put<UserBadge>(`${this.#ownPath}/badges/${encodeURIComponent(badge.badgeId)}`, { hidden, showcased });
			const apply = (list: UserBadge[]) => list.map((b) => (b.badgeId === badge.badgeId ? { ...b, hidden: updated.hidden, showcased: updated.showcased } : b));
			if (this.user?.badges) this.user.badges = apply(this.user.badges);
			const profile = userDialog.profileOf(this.id);
			if (profile?.badges) userDialog.setProfile(this.id, { ...profile, badges: apply(profile.badges) });
			toast.success(m.message_badge_updated());
		} catch (err) {
			toastError(err);
		}
	}

	/** The original's Show Avatar Author (upstream issues 15 and 109): the avatar, or failing that its author. */
	async showAvatarAuthor(): Promise<void> {
		const image = this.user?.currentAvatarImageUrl || this.user?.currentAvatarThumbnailImageUrl;
		if (!image) return;
		try {
			const warning = await openAvatarFromImage(image, this.id);
			if (warning) toast.warning(warning);
		} catch (err) {
			toastError(err);
		}
	}
}
