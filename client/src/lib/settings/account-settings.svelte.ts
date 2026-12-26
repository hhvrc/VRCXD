import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';
import { toast } from 'svelte-sonner';
import { accountPath, api, ApiError } from '#lib/api/client.js';
import type { AccountSettings, Favorites } from '#lib/api/types.js';
import { PendingEdits } from './pending-edits.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { toastError } from '#lib/helpers/feedback.js';

// The original's app settings for the account this browser works as (GET/PUT
// /1/accounts/{id}/settings: screenshot helper, YouTube API, quit fix, resource loads and the
// rest), which the settings page's tabs read and change. A change shows at once and is then
// replaced by what the server saved; a failed save is said where the settings are shown.

export type FriendGroupOption = { value: string; label: string };

class AccountSettingsState {
	/** The account's settings as last read or saved; null until read. */
	settings = $state<AccountSettings | null>(null);
	/** Why the last read or save failed, or ''. */
	error = $state('');
	/** The YouTube API key as typed, saved only once YouTube accepts it. */
	youtubeKeyDraft = $state('');
	testingYoutubeKey = $state(false);
	/** The Social tab's favorite groups picker: VRChat's friend groups, then the local ones. */
	friendGroupOptions = $state<FriendGroupOption[]>([]);

	private edits?: PendingEdits<AccountSettings>;
	private owner = '';
	private generation = 0;

	reset(owner: string) {
		if (owner === this.owner) return;
		this.owner = owner;
		this.generation++;
		this.edits = undefined;
		this.settings = null;
		this.friendGroupOptions = [];
		this.error = this.youtubeKeyDraft = '';
		this.testingYoutubeKey = false;
	}

	/** A native picker can outlive the account and even a switch away and back. */
	guard() {
		const generation = this.generation;
		return () => generation === this.generation && this.owner === vrchatAuth.ownerUserId;
	}

	async load() {
		const owner = vrchatAuth.ownerUserId;
		this.reset(owner ?? '');
		if (!owner) return;
		const pending = this.edits;
		if (pending) {
			let tail;
			do {
				tail = pending.settled();
				await tail;
			} while (tail !== pending.settled());
		}
		if (owner !== vrchatAuth.ownerUserId || pending !== this.edits) return;
		this.generation++;
		this.edits = undefined;
		this.settings = null;
		this.testingYoutubeKey = false;
		const current = this.guard();
		void this.loadFriendGroups(owner, current);
		try {
			const path = accountPath(owner, '/settings');
			const settings = await api.get<AccountSettings>(path);
			// A refresh() that answered first is as new, and may already carry a change.
			if (!current() || this.edits) return;
			this.youtubeKeyDraft = settings.youtubeApiKey;
			this.adopt(settings, current);
		} catch (err) {
			if (current() && !this.edits) {
				this.settings = null;
				this.edits = undefined;
				this.error = ApiError.from(err).message;
			}
		}
	}

	private adopt(settings: AccountSettings, current: () => boolean) {
		this.settings = settings;
		this.error = '';
		this.edits = new PendingEdits(settings, current, (value) => this.settings = value);
	}

	/**
	 * Reads the settings again without taking the shown ones away, for a view outside the settings
	 * page, which may be opened over it or hours after the last read. A save replaces every setting
	 * but the safe avatar, so one made on an old copy would undo what another browser changed. Tells whether there are
	 * settings to change.
	 */
	async refresh(): Promise<boolean> {
		const owner = vrchatAuth.ownerUserId;
		this.reset(owner ?? '');
		if (!owner) return false;
		const current = this.guard();
		const edits = this.edits;
		const tail = edits?.settled();
		await tail;
		if (!current()) return false;
		try {
			const settings = await api.get<AccountSettings>(accountPath(owner, '/settings'));
			if (!current()) return false;
			// A change made meanwhile, or another read, is newer than this answer.
			if (edits !== this.edits || tail !== edits?.settled()) return !!this.edits;
			// The key being typed on the page underneath is kept.
			if (!this.settings || this.youtubeKeyDraft === this.settings.youtubeApiKey) this.youtubeKeyDraft = settings.youtubeApiKey;
			this.adopt(settings, current);
			return true;
		} catch (err) {
			if (current()) this.error = ApiError.from(err).message;
			return false;
		}
	}

	async save(patch: Partial<AccountSettings>) {
		if (!this.edits || this.owner !== vrchatAuth.ownerUserId) return false;
		const path = accountPath(this.owner, '/settings');
		const current = this.guard();
		return this.edits.save((settings) => ({ ...settings, ...patch }), async (next) => {
			const body = { ...next };
			// The server keeps the safe avatar when a save leaves it out. This copy of it may be older than
			// what another browser chose, so only a change of it is sent.
			if (!('safeAvatarId' in patch)) delete body.safeAvatarId;
			const saved = await api.put<AccountSettings>(path, body);
			if (current()) this.error = '';
			return saved;
		}, (err) => this.error = ApiError.from(err).message);
	}

	/** The original's YouTubeApiDialog: a blank key is removed, any other is saved only when YouTube accepts it (upstream PR 1450). */
	async testYouTubeKey() {
		if (!this.settings || !this.owner || this.owner !== vrchatAuth.ownerUserId) return;
		const current = this.guard();
		const key = this.youtubeKeyDraft.trim();
		if (!key) {
			if (await this.save({ youtubeApiKey: '' })) toast.success('YouTube API key removed');
			return;
		}
		this.testingYoutubeKey = true;
		try {
			const result = await api.post<{ valid: boolean }>(accountPath(this.owner, '/settings/youtube-key-test'), { apiKey: key });
			if (!current()) return;
			if (result.valid) {
				if (await this.save({ youtubeApiKey: key })) toast.success('YouTube API key valid!');
			} else {
				this.youtubeKeyDraft = this.settings.youtubeApiKey;
				toast.error('Invalid YouTube API key');
			}
		} catch (err) {
			if (current()) toastError(err);
		} finally {
			if (current()) this.testingYoutubeKey = false;
		}
	}

	private async loadFriendGroups(owner: string, current: () => boolean) {
		try {
			const [remote, local] = await Promise.all([
				api.get<Favorites>(accountPath(owner, '/favorites'), { type: 'Friend' }),
				api.get<{ name: string }[]>(accountPath(owner, '/favorites/local/groups'), { type: 'Friend' })
			]);
			if (!current()) return;
			this.friendGroupOptions = [
				...remote.groups.filter((g) => g.type === 'friend').map((g) => ({ value: `friend:${g.name}`, label: g.displayName || g.name })),
				...local.map((g) => ({ value: `local:${g.name}`, label: g.name }))
			];
		} catch {
			// The picker is offered empty; the favorites page says why they cannot be read.
			if (current()) this.friendGroupOptions = [];
		}
	}
}

export const accountSettings = new AccountSettingsState();

export type StatusPreset = { status: string; statusDescription: string };
type Change = { presets: StatusPreset[]; outcome: 'ok' | 'exists' | 'limit' };

const STORAGE_KEY = 'VRCX_statusPresets';
export const MAX_PRESETS = 10;

function same(a: StatusPreset, b: StatusPreset) {
	return a.status === b.status && a.statusDescription === b.statusDescription;
}

// Previous versions shared presets across the entire browser. Only an explicit save
// in Edit Profile moves a pair into the current account.
export class StatusPresets {
	list = $state<StatusPreset[]>([]);
	local = $state<StatusPreset[]>([]);
	busy = $state(false);
	private session?: { path: string; read: number };

	start(owner: string) {
		this.list = [];
		this.busy = false;
		const old = readSetting<unknown>(STORAGE_KEY, []);
		this.local = Array.isArray(old) ? old.filter((p) => typeof p?.status === 'string' && typeof p.statusDescription === 'string') : [];
		const session = this.session = { path: accountPath(owner, '/settings/status-presets'), read: 0 };
		return () => {
			if (this.session !== session) return;
			this.session = undefined;
			this.list = [];
			this.local = [];
			this.busy = false;
		};
	}

	async refresh() {
		const session = this.session;
		if (!session) return;
		const read = ++session.read;
		try {
			const presets = await api.get<StatusPreset[]>(session.path);
			if (this.session === session && read === session.read) this.list = presets;
		} catch (error) {
			if (this.session === session && read === session.read) throw error;
		}
	}

	forgetLocal(preset: StatusPreset) {
		this.local = this.local.filter((p) => !same(p, preset));
		storeSetting(STORAGE_KEY, this.local);
	}

	async change(preset: StatusPreset, remove = false) {
		const session = this.session;
		if (!session || this.busy) return;
		this.busy = true;
		try {
			const result = await api.put<Change>(session.path, { ...preset, remove });
			if (this.session !== session) return;
			session.read++;
			this.list = result.presets;
			if (!remove && result.outcome !== 'limit' && this.local.some((p) => same(p, preset))) this.forgetLocal(preset);
			return result.outcome;
		} catch (error) {
			if (this.session === session) throw error;
		} finally {
			if (this.session === session) this.busy = false;
		}
	}
}

export const statusPresets = new StatusPresets();
