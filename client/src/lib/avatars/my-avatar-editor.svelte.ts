import { accountPath, api } from '#lib/api/client.js';
import type { Avatar } from '#lib/api/types.js';
import type { LiveAvatar } from './avatar-details.svelte.js';
import { Latest } from '#lib/helpers/latest.js';
import { m } from '#lib/paraglide/messages.js';

export class MyAvatarEditor {
	readonly #latest = new Latest();
	readonly #owner: () => string;
	path = $state('');
	imageUrl = $state('');
	stylesAvatar = $state<LiveAvatar>();

	constructor(owner: () => string) {
		this.#owner = owner;
	}

	cancel() {
		this.#latest.cancel();
		this.stylesAvatar = undefined;
	}

	image(avatar: Avatar) {
		this.cancel();
		this.path = accountPath(this.#owner(), `/avatars/${encodeURIComponent(avatar.id)}`);
		this.imageUrl = avatar.imageUrl ?? '';
	}

	// The list has local tags and no style IDs. Editing the author tags needs the
	// complete VRChat tag list and styles for this avatar or the save could clear them.
	async styles(id: string) {
		this.cancel();
		const current = this.#latest.start();
		const owner = this.#owner();
		const path = accountPath(owner, `/avatars/${encodeURIComponent(id)}`);
		try {
			const { avatar } = await api.get<{ avatar?: LiveAvatar | null }>(`${path}/details`);
			if (!current() || this.#owner() !== owner) return;
			if (avatar?.id !== id || avatar.authorId !== owner) throw new Error(m.message_avatar_lookup_failed());
			this.path = path;
			this.stylesAvatar = avatar;
		} catch (error) {
			if (current() && this.#owner() === owner) throw error;
		}
	}
}
