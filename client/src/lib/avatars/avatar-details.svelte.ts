import { accountPath, api, ApiError } from '#lib/api/client.js';
import { getStoredOrFresh } from '#lib/api/stored-or-fresh.js';
import { showStoredThenLive } from '#lib/api/stored-then-live.js';
import type { Avatar } from '#lib/api/types.js';
import { readFileAnalysis, type FileAnalysis } from '#lib/content/file-analysis.js';
import { availablePlatforms } from '#lib/details.js';
import { DetailActions } from '#lib/helpers/detail-actions.svelte.js';
import { sanitizeEntity } from '#lib/helpers/format.js';
import { Latest } from '#lib/helpers/latest.js';
import { m } from '#lib/paraglide/messages.js';
import { userDialog } from '#lib/people/user-dialog.svelte.js';

// The avatar pop-up's state and commands: the original's AvatarDialog (showAvatarDialog and
// useAvatarDialogCommands). The component renders this. An avatar is read on demand and per item,
// so it is not a live topic: the server says it changed (onItemChanged) and the dialog loads it again.

export type AvatarPackage = { platform?: string; unityVersion?: string; unitySortNumber?: number; performanceRating?: string; variant?: string; impostorizerVersion?: string | null; assetUrl?: string };

export type LiveAvatar = {
	id: string;
	name: string;
	description?: string | null;
	authorId?: string | null;
	authorName?: string | null;
	imageUrl?: string | null;
	thumbnailImageUrl?: string | null;
	releaseStatus?: string | null;
	tags?: string[];
	version?: number | null;
	created_at?: string | null;
	updated_at?: string | null;
	styles?: { primary?: string; secondary?: string } | null;
	unityPackages?: AvatarPackage[];
	platforms?: string[];
	impostorVersion?: string | null;
	performance?: { standalonewindows?: string; android?: string; ios?: string } | null;
	unityPackageUrl?: string | null;
	productId?: string | null;
	publishedListings?: { listingId: string; displayName?: string; description?: string; priceTokens?: number; imageId?: string | null }[] | null;
};

type Details = { avatar?: LiveAvatar | null; isBlocked: boolean; isCurrent: boolean; timeSpentMs: number };

/**
 * What became of one read: it `loaded`, VRChat or the server has nothing for it (`absent`), or it
 * `failed`. A failed read used to look like an absent one, so the dialog could not say it.
 */
export type PartStatus = 'loaded' | 'absent' | 'failed';
export type AvatarParts = { stored: PartStatus; live: PartStatus; files: PartStatus };

const noParts = (): AvatarParts => ({ stored: 'absent', live: 'absent', files: 'absent' });

export class AvatarDetails {
	id = $state('');
	avatar = $state<LiveAvatar | undefined>();
	// Once the package list arrives, a stale rating cannot make an impostor playable.
	readonly platforms = $derived.by(() => {
		const avatar = this.avatar;
		if (avatar?.unityPackages) return availablePlatforms(avatar.unityPackages);
		if (avatar?.platforms?.length) return new Set(avatar.platforms);
		return new Set(Object.entries(avatar?.performance ?? {}).filter(([, rating]) => rating).map(([platform]) => platform));
	});
	// As in avatarCoordinator, the last impostor wins even if it has no version.
	readonly impostor = $derived.by(() => {
		const avatar = this.avatar;
		if (avatar?.unityPackages) return avatar.unityPackages.findLast((p) => p.variant === 'impostor');
		return avatar?.impostorVersion ? { impostorizerVersion: avatar.impostorVersion } : undefined;
	});
	isBlocked = $state(false);
	isCurrent = $state(false);
	timeSpentMs = $state(0);
	/** Why nothing could be shown, while there is no avatar to show. */
	loadError = $state('');
	/** Why VRChat's own answer failed, when it did. */
	liveError = $state('');
	/** Why VRChat's analysis of the bundles failed, when it did. */
	filesError = $state('');
	/** The original's fileAnalysis: each platform's bundle, from VRChat's analysis. */
	fileAnalysis = $state<Record<string, FileAnalysis>>({});
	parts = $state<AvatarParts>(noParts());
	readonly actions = new DetailActions(() => this.load(this.id));

	readonly #owner: () => string;
	readonly #latest = new Latest();
	#analysis: Promise<void> = Promise.resolve();

	constructor(owner: () => string) {
		this.#owner = owner;
	}

	get base(): string {
		return `${accountPath(this.#owner())}/avatars/${encodeURIComponent(this.id)}`;
	}

	get isOwner(): boolean {
		return !!this.avatar && this.avatar.authorId === this.#owner();
	}

	/** Resolves when the file analysis, which the page does not wait for, has been read. */
	whenAnalysed(): Promise<void> {
		return this.#analysis;
	}

	/** Shows another avatar: what was shown goes, and the new one loads. */
	open(id: string): void {
		this.id = id;
		this.avatar = undefined;
		this.fileAnalysis = {};
		this.parts = noParts();
		this.actions.reset();
		void this.load(id);
	}

	async load(id: string): Promise<void> {
		const owner = this.#owner();
		if (!owner || !id) return;
		const current = this.#latest.start();
		this.loadError = '';
		this.liveError = '';
		this.filesError = '';
		this.parts = noParts();
		const path = `${accountPath(owner)}/avatars/${encodeURIComponent(id)}`;
		try {
			// Both go out at once: the stored avatar shows at once, and VRChat's answer replaces it when it comes.
			const shown = await showStoredThenLive({
				// The stored row is what the memo hangs off, and what shows when VRChat hides the avatar.
				stored: getStoredOrFresh<Avatar | undefined>(`/1/avatars/${encodeURIComponent(id)}`, owner, { onlyWhenMissing: true, freshMayFail: true }).then(
					(stored) => {
						if (current()) this.parts.stored = stored && !stored.isStub ? 'loaded' : 'absent';
						return stored;
					},
					(err) => {
						if (current()) this.parts.stored = 'failed';
						throw err;
					}
				),
				live: api.get<Details>(`${path}/details`).then(
					(details) => {
						if (current()) this.parts.live = details?.avatar ? 'loaded' : 'absent';
						return details;
					},
					(err) => {
						// The stored row still shows; the part says it failed instead of looking absent.
						if (current()) {
							this.parts.live = 'failed';
							this.liveError = ApiError.from(err).message;
						}
						return undefined;
					}
				),
				isCurrent: current,
				isStub: (stored) => !!stored?.isStub,
				showStored: (stored) => {
					if (!stored) return false;
					// A reload keeps what it shows until VRChat's answer replaces it.
					if (this.avatar) return true;
					this.avatar = {
						...stored,
						created_at: stored.createdAt,
						updated_at: stored.updatedAt,
						performance: { standalonewindows: stored.performancePc, android: stored.performanceAndroid, ios: stored.performanceIos }
					} as unknown as LiveAvatar;
					return true;
				},
				showLive: (details) => {
					this.isBlocked = details?.isBlocked ?? false;
					this.isCurrent = details?.isCurrent ?? false;
					this.timeSpentMs = details?.timeSpentMs ?? 0;
					if (!details?.avatar) return false;
					// The original's sanitizeEntityJson on an avatar it applies; the stored row is clean already.
					this.avatar = sanitizeEntity(details.avatar, ['name', 'description']);
					return true;
				}
			});
			if (!current()) return;
			if (!shown || !this.avatar) {
				this.loadError = this.parts.live === 'failed' ? this.liveError : 'VRChat will not show this avatar, and the server has never seen it.';
				return;
			}
			userDialog.setLabel(id, this.avatar.name);
			this.#analysis = readFileAnalysis(owner, 'avatars', id).then(
				(found) => {
					if (!current()) return;
					this.fileAnalysis = found;
					this.parts.files = Object.keys(found).length ? 'loaded' : 'absent';
				},
				(err) => {
					if (!current()) return;
					this.parts.files = 'failed';
					this.filesError = ApiError.from(err).message;
				}
			);
		} catch (err) {
			if (current()) this.loadError = ApiError.from(err).message;
		}
	}

	// The commands. Each asks first, as the original's confirm of the same name does, runs, says so
	// and loads the avatar again; a failure shows in `actions.error`.

	select(): Promise<boolean> {
		return this.actions.act(() => api.post(`${this.base}/select`), m.message_avatar_selected());
	}

	block(): void {
		this.actions.confirm(m.dialog_avatar_actions_block(), () => api.post(`${this.base}/block`), m.message_avatar_blocked());
	}

	unblock(): void {
		this.actions.confirm(m.dialog_avatar_actions_unblock(), () => api.delete(`${this.base}/block`), m.message_avatar_unblocked());
	}

	selectFallback(): void {
		this.actions.confirm(m.dialog_avatar_actions_select_fallback(), () => api.post(`${this.base}/fallback`), m.message_avatar_fallback_changed());
	}

	setReleaseStatus(releaseStatus: 'public' | 'private'): void {
		const isPublic = releaseStatus === 'public';
		this.actions.confirm(
			isPublic ? m.dialog_avatar_actions_make_public() : m.dialog_avatar_actions_make_private(),
			() => api.put(this.base, { releaseStatus }),
			isPublic ? m.message_avatar_updated_public() : m.message_avatar_updated_private()
		);
	}

	rename(): void {
		this.actions.prompting = {
			get title() { return m.prompt_rename_avatar_header(); },
			get description() { return m.prompt_rename_avatar_description(); },
			get errorMessage() { return m.prompt_rename_avatar_input_error(); },
			value: this.avatar?.name ?? '',
			run: (name) => this.actions.act(() => api.put(this.base, { name }), m.prompt_rename_avatar_message_success())
		};
	}

	changeDescription(): void {
		this.actions.prompting = {
			get title() { return m.prompt_change_avatar_description_header(); },
			get description() { return m.prompt_change_avatar_description_description(); },
			get errorMessage() { return m.prompt_change_avatar_description_input_error(); },
			value: this.avatar?.description ?? '',
			multiline: true,
			run: (description) => this.actions.act(() => api.put(this.base, { description }), m.prompt_change_avatar_description_message_success())
		};
	}

	createImpostor(): void {
		this.actions.confirm(m.dialog_avatar_actions_create_impostor(), () => api.post(`${this.base}/impostor`), m.message_avatar_impostor_queued());
	}

	deleteImpostor(): void {
		this.actions.confirm(m.dialog_avatar_actions_delete_impostor(), () => api.delete(`${this.base}/impostor`), m.message_avatar_impostor_deleted());
	}

	regenerateImpostor(): void {
		this.actions.confirm(
			m.dialog_avatar_actions_regenerate_impostor(),
			async () => {
				await api.delete(`${this.base}/impostor`);
				await api.post(`${this.base}/impostor`);
			},
			m.message_avatar_impostor_regenerated()
		);
	}

	/** Deletes the avatar and steps back to what was open before; nothing to reload. */
	remove(): void {
		this.actions.confirming = {
			command: m.dialog_avatar_actions_delete(),
			run: async () => {
				await this.actions.act(() => api.delete(this.base), m.message_avatar_deleted(), false);
				if (!this.actions.error) userDialog.back();
			}
		};
	}
}
