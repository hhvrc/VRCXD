import { api } from '#lib/api/client.js';
import type { UserPictures } from '#lib/people/user-display.js';

// The signed-in user's own profile card fields, for the cosmetic hover preview (the original's
// CosmeticPreviewCard reads its currentUser). Read once per account from the stored user.
export type OwnProfile = UserPictures & { id: string; displayName?: string; pronouns?: string | null; statusDescription?: string | null };

class OwnProfileState {
	value = $state.raw<OwnProfile | null>(null);
	#loadedFor = '';

	/** Reads the account's profile the first time it is asked for; call from an effect. */
	load(account: string | null | undefined) {
		if (!account || this.#loadedFor === account) return;
		this.#loadedFor = account;
		this.value = null;
		api.get<OwnProfile>(`/1/users/${encodeURIComponent(account)}`).then(
			(user) => {
				if (this.#loadedFor === account) this.value = user;
			},
			// The card still shows the cosmetic without the user's picture; the next card asks again.
			() => (this.#loadedFor = '')
		);
	}
}

export const ownProfile = new OwnProfileState();
