import { accountPath, api, ApiError } from '#lib/api/client.js';
import { getStoredOrFresh } from '#lib/api/stored-or-fresh.js';
import { showStoredThenLive } from '#lib/api/stored-then-live.js';
import type { Friend, World } from '#lib/api/types.js';
import { readFileAnalysis, type FileAnalysis } from '#lib/content/file-analysis.js';
import { DetailActions } from '#lib/helpers/detail-actions.svelte.js';
import { sanitizeEntity } from '#lib/helpers/format.js';
import { Latest } from '#lib/helpers/latest.js';
import { canOpenInGame, createAndSelfInvite } from '#lib/instances/instance-launch.svelte.js';
import { m } from '#lib/paraglide/messages.js';
import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
import { userDialog } from '#lib/people/user-dialog.svelte.js';

// The world pop-up's state and commands: the original's WorldDialog (showWorldDialog and
// useWorldDialogCommands). The component renders this. A world is read on demand and per item, so
// it is not a live topic: the server says it changed (onItemChanged) and the dialog loads it again.

export type LiveWorld = {
	id: string;
	name: string;
	description?: string;
	authorId?: string;
	authorName?: string;
	capacity?: number;
	recommendedCapacity?: number;
	imageUrl?: string;
	thumbnailImageUrl?: string;
	releaseStatus?: string;
	tags?: string[];
	version?: number;
	visits?: number;
	favorites?: number;
	heat?: number;
	popularity?: number;
	publicOccupants?: number;
	privateOccupants?: number;
	previewYoutubeId?: string;
	labsPublicationDate?: string;
	publicationDate?: string;
	created_at?: string;
	updated_at?: string;
	instances?: [string, number][];
	unityPackages?: { platform?: string; unityVersion?: string; unitySortNumber?: number; variant?: string; created_at?: string; assetUrl?: string }[];
	assetUrl?: string;
	urlList?: string[] | null;
	disabledPropAbilities?: string[] | null;
	aiDisclosure?: string | null;
	storeId?: string | null;
	unityPackageUrl?: string | null;
};
export type WorldStats = { visitCount: number; lastVisit?: string; timeSpentMs: number };

/**
 * What became of one read: it `loaded`, VRChat or the server has nothing for it (`absent`), or it
 * `failed`. A failed read used to look like an absent one, so the dialog could not say it.
 */
export type PartStatus = 'loaded' | 'absent' | 'failed';
export type WorldParts = { stored: PartStatus; live: PartStatus; stats: PartStatus; friends: PartStatus; home: PartStatus; persist: PartStatus; files: PartStatus };
export type WorldPart = keyof WorldParts;

const noParts = (): WorldParts => ({ stored: 'absent', live: 'absent', stats: 'absent', friends: 'absent', home: 'absent', persist: 'absent', files: 'absent' });

export class WorldDetails {
	id = $state('');
	world = $state<LiveWorld | undefined>();
	stats = $state<WorldStats | undefined>();
	friends = $state<Friend[]>([]);
	homeLocation = $state('');
	hasPersistData = $state(false);
	/** Why nothing could be shown, while there is no world to show. */
	loadError = $state('');
	/** Why a part's read failed, for the parts that did. */
	errors = $state<Partial<Record<WorldPart, string>>>({});
	/** The original's fileAnalysis: each platform's bundle, from VRChat's analysis. */
	fileAnalysis = $state<Record<string, FileAnalysis>>({});
	parts = $state<WorldParts>(noParts());
	readonly actions = new DetailActions(() => this.load(this.id));

	readonly #owner: () => string;
	readonly #latest = new Latest();
	#analysis: Promise<void> = Promise.resolve();

	constructor(owner: () => string) {
		this.#owner = owner;
	}

	get base(): string {
		return `${accountPath(this.#owner())}/worlds/${encodeURIComponent(this.id)}`;
	}

	get isAuthor(): boolean {
		return !!this.world && this.world.authorId === this.#owner();
	}

	get isHome(): boolean {
		return this.homeLocation === this.id;
	}

	/** Resolves when the file analysis, which the page does not wait for, has been read. */
	whenAnalysed(): Promise<void> {
		return this.#analysis;
	}

	/** Shows another world: what was shown goes, and the new one loads. */
	open(id: string): void {
		this.id = id;
		this.world = undefined;
		this.stats = undefined;
		this.fileAnalysis = {};
		this.parts = noParts();
		this.errors = {};
		this.actions.reset();
		void this.load(id);
	}

	async load(id: string): Promise<void> {
		const owner = this.#owner();
		if (!owner || !id) return;
		this.id = id;
		const current = this.#latest.start();
		this.loadError = '';
		this.errors = {};
		this.parts = noParts();
		const path = `${accountPath(owner)}/worlds/${encodeURIComponent(id)}`;
		// Each read fills its part when it answers and says how it went; a failure is the part's status,
		// not a value that looks like "nothing there".
		const part = <T>(name: WorldPart, read: Promise<T>, show: (value: T) => PartStatus, onFail: () => void): Promise<void> =>
			read.then(
				(value) => {
					if (current()) this.parts[name] = show(value);
				},
				(err) => {
					if (!current()) return;
					this.parts[name] = 'failed';
					this.errors[name] = ApiError.from(err).message;
					onFail();
				}
			);
		const others = [
			part('stats', api.get<WorldStats>(`${path}/stats`), (next) => ((this.stats = next), next ? 'loaded' : 'absent'), () => (this.stats = undefined)),
			part('friends', sidebarData.ensureFriends(), (next) => ((this.friends = next), 'loaded'), () => (this.friends = [])),
			part(
				'home',
				api.get<{ userId: string; homeLocation?: string }[]>('/1/accounts'),
				(accounts) => {
					this.homeLocation = accounts.find((a) => a.userId === owner)?.homeLocation ?? '';
					return this.homeLocation ? 'loaded' : 'absent';
				},
				() => (this.homeLocation = '')
			),
			part('persist', api.get<boolean>(`${path}/persist`), (next) => ((this.hasPersistData = next), next ? 'loaded' : 'absent'), () => (this.hasPersistData = false))
		];
		try {
			const shown = await showStoredThenLive({
				// The stored row is what the memo hangs off, so make sure there is one.
				stored: getStoredOrFresh<World>(`/1/worlds/${encodeURIComponent(id)}`, owner, { onlyWhenMissing: true }).then(
					(stored) => {
						if (current()) this.parts.stored = stored && !stored.isStub ? 'loaded' : 'absent';
						return stored;
					},
					(err) => {
						if (current()) this.parts.stored = 'failed';
						throw err;
					}
				),
				live: api.get<LiveWorld | null>(`${path}/live`).then(
					(world) => {
						if (current()) this.parts.live = world ? 'loaded' : 'absent';
						return world;
					},
					(err) => {
						// The stored row still shows; the part says it failed instead of looking absent.
						if (current()) {
							this.parts.live = 'failed';
							this.errors.live = ApiError.from(err).message;
						}
						return null;
					}
				),
				isCurrent: current,
				isStub: (stored) => stored.isStub,
				showStored: (stored) => {
					// A reload keeps what it shows until VRChat's answer replaces it.
					if (this.world) return true;
					this.world = { ...stored, created_at: stored.createdAt, updated_at: stored.updatedAt } as unknown as LiveWorld;
					return true;
				},
				showLive: (live) => {
					if (!live) return false;
					// The original's sanitizeEntityJson on a world it applies; the stored row is clean already.
					this.world = sanitizeEntity(live, ['name', 'description']);
					return true;
				}
			});
			if (current()) {
				if (shown && this.world) {
					userDialog.setLabel(id, this.world.name);
					this.#analysis = readFileAnalysis(owner, 'worlds', id).then(
						(found) => {
							if (!current()) return;
							this.fileAnalysis = found;
							this.parts.files = Object.keys(found).length ? 'loaded' : 'absent';
						},
						(err) => {
							if (!current()) return;
							this.parts.files = 'failed';
							this.errors.files = ApiError.from(err).message;
						}
					);
				} else if (this.parts.live === 'failed') {
					this.loadError = this.errors.live ?? '';
				}
			}
		} catch (err) {
			// VRChat's own refusal says more than the stored read's miss.
			if (current()) this.loadError = this.parts.live === 'failed' ? (this.errors.live ?? '') : ApiError.from(err).message;
		}
		await Promise.all(others);
	}

	// The commands. Each asks first, as the original's confirm of the same name does, runs, says so
	// and loads the world again; a failure shows in `actions.error`.

	resetHome(): void {
		this.actions.confirm(m.dialog_world_actions_reset_home(), () => api.delete(accountPath(this.#owner(), '/home')), m.message_world_home_reset());
	}

	makeHome(): void {
		this.actions.confirm(
			m.dialog_world_actions_make_home(),
			() => api.put(accountPath(this.#owner(), `/home/${encodeURIComponent(this.id)}`)),
			m.message_world_home_updated()
		);
	}

	deletePersistentData(): void {
		this.actions.confirm(m.dialog_world_actions_delete_persistent_data(), () => api.delete(`${this.base}/persist`), m.message_world_persistent_data_deleted());
	}

	publish(): void {
		this.actions.confirm(m.dialog_world_actions_publish_to_labs(), () => api.put(`${this.base}/publish`), m.message_world_published());
	}

	unpublish(): void {
		this.actions.confirm(m.dialog_world_actions_unpublish(), () => api.delete(`${this.base}/publish`), m.message_world_unpublished());
	}

	/** The original's New Instance and Self Invite, or its open in the game when the PC's game can. */
	newInstanceAndInvite(): Promise<boolean> {
		return this.actions.act(() => createAndSelfInvite(this.id), canOpenInGame() ? m.message_instance_opened_in_game() : m.message_invite_self_sent(), false);
	}

	copyName(): void {
		this.actions.copy(this.world?.name ?? '', m.message_world_name_copied());
	}

	copyId(): void {
		this.actions.copy(this.id, m.message_world_id_copied());
	}

	#promptSave(text: { title: string; description: string; errorMessage: string; done: string }, field: string, value: string, options: { multiline?: boolean; numeric?: boolean } = {}): void {
		this.actions.prompting = {
			title: text.title,
			description: text.description,
			errorMessage: text.errorMessage,
			value,
			...options,
			run: (answer) => this.actions.act(() => api.put(this.base, { [field]: options.numeric ? Number(answer) : answer }), text.done)
		};
	}

	rename(): void {
		this.#promptSave(
			{ title: m.prompt_rename_world_header(), description: m.prompt_rename_world_description(), errorMessage: m.prompt_rename_world_input_error(), done: m.prompt_rename_world_message_success() },
			'name',
			this.world?.name ?? ''
		);
	}

	changeDescription(): void {
		this.#promptSave(
			{
				title: m.prompt_change_world_description_header(),
				description: m.prompt_change_world_description_description(),
				errorMessage: m.prompt_change_world_description_input_error(),
				done: m.prompt_change_world_description_message_success()
			},
			'description',
			this.world?.description ?? '',
			{ multiline: true }
		);
	}

	changeCapacity(): void {
		this.#promptSave(
			{
				title: m.prompt_change_world_capacity_header(),
				description: m.prompt_change_world_capacity_description(),
				errorMessage: m.prompt_change_world_capacity_input_error(),
				done: m.prompt_change_world_capacity_message_success()
			},
			'capacity',
			String(this.world?.capacity ?? ''),
			{ numeric: true }
		);
	}

	changeRecommendedCapacity(): void {
		this.#promptSave(
			{
				title: m.prompt_change_world_recommended_capacity_header(),
				description: m.prompt_change_world_recommended_capacity_description(),
				errorMessage: m.prompt_change_world_recommended_capacity_input_error(),
				done: m.prompt_change_world_recommended_capacity_message_success()
			},
			'recommendedCapacity',
			String(this.world?.recommendedCapacity ?? ''),
			{ numeric: true }
		);
	}

	changePreview(): void {
		this.actions.prompting = {
			get title() { return m.prompt_change_world_preview_header(); },
			get description() { return m.prompt_change_world_preview_description(); },
			get errorMessage() { return m.prompt_change_world_preview_input_error(); },
			allowEmpty: true,
			value: this.world?.previewYoutubeId ? `https://www.youtube.com/watch?v=${this.world.previewYoutubeId}` : '',
			run: async (raw) => {
				// An empty value removes the preview, as the original does since upstream 5fc0b0c3.
				const text = raw.trim();
				const current = this.world?.previewYoutubeId ?? '';
				const id = text.length <= 11 ? text : /(?:youtu\.be\/|[?&]v=|\/embed\/)([\w-]{11})/.exec(text)?.[1];
				if (id === current) {
					this.actions.prompting = undefined;
					return;
				}
				if (id === undefined) {
					this.actions.error = m.prompt_change_world_preview_message_error();
					this.actions.prompting = undefined;
					return;
				}
				await this.actions.act(() => api.put(this.base, { previewYoutubeId: id }), m.prompt_change_world_preview_message_success());
			}
		};
	}

	/** Deletes the world and steps back to what was open before; nothing to reload. */
	remove(): void {
		this.actions.confirming = {
			command: m.dialog_world_actions_delete(),
			run: async () => {
				await this.actions.act(() => api.delete(this.base), m.message_world_deleted(), false);
				if (!this.actions.error) userDialog.back();
			}
		};
	}
}
