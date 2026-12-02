import { toast } from 'svelte-sonner';
import { accountPath, api, ApiError } from '#lib/api/client.js';
import type { AccountSettings, Favorites } from '#lib/api/types.js';
import { ownPath, vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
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

	async load() {
		const owner = vrchatAuth.ownerUserId;
		if (!owner) return;
		void this.loadFriendGroups(owner);
		try {
			this.settings = await api.get<AccountSettings>(ownPath('/settings'));
			this.youtubeKeyDraft = this.settings.youtubeApiKey;
			this.error = '';
		} catch (err) {
			this.error = ApiError.from(err).message;
		}
	}

	/** Saves a change: shown at once, then what the server saved. */
	async save(patch: Partial<AccountSettings>) {
		if (!vrchatAuth.ownerUserId || !this.settings) return;
		const next = { ...this.settings, ...patch };
		this.settings = next;
		try {
			this.settings = await api.put<AccountSettings>(ownPath('/settings'), next);
			this.error = '';
		} catch (err) {
			this.error = ApiError.from(err).message;
		}
	}

	/** The original's YouTubeApiDialog: a blank key is removed, any other is saved only when YouTube accepts it (upstream PR 1450). */
	async testYouTubeKey() {
		if (!this.settings || !vrchatAuth.ownerUserId) return;
		const key = this.youtubeKeyDraft.trim();
		if (!key) {
			await this.save({ youtubeApiKey: '' });
			toast.success('YouTube API key removed');
			return;
		}
		this.testingYoutubeKey = true;
		try {
			const result = await api.post<{ valid: boolean }>(ownPath('/settings/youtube-key-test'), { apiKey: key });
			if (result.valid) {
				await this.save({ youtubeApiKey: key });
				toast.success('YouTube API key valid!');
			} else {
				this.youtubeKeyDraft = this.settings.youtubeApiKey;
				toast.error('Invalid YouTube API key');
			}
		} catch (err) {
			toastError(err);
		} finally {
			this.testingYoutubeKey = false;
		}
	}

	async loadFriendGroups(owner: string) {
		try {
			const [remote, local] = await Promise.all([
				api.get<Favorites>(accountPath(owner, '/favorites'), { type: 'Friend' }),
				api.get<{ name: string }[]>(accountPath(owner, '/favorites/local/groups'), { type: 'Friend' })
			]);
			this.friendGroupOptions = [
				...remote.groups.filter((g) => g.type === 'friend').map((g) => ({ value: `friend:${g.name}`, label: g.displayName || g.name })),
				...local.map((g) => ({ value: `local:${g.name}`, label: g.name }))
			];
		} catch {
			// The picker is offered empty; the favorites page says why they cannot be read.
			this.friendGroupOptions = [];
		}
	}
}

export const accountSettings = new AccountSettingsState();
