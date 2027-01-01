import { toast } from 'svelte-sonner';
import { AVATAR_ID } from '#lib/instances/launch-command.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { m } from '#lib/paraglide/messages.js';
import { accountSettings } from '#lib/settings/account-settings.svelte.js';

// The account's one safe avatar, a setting of VRCXD's own: the server switches to it when the live
// game log shows a join to an instance that is not 18+. Here it is only chosen and cleared;
// nothing in the client asks VRChat to switch.

/** A pasted avatar id as VRChat writes it, or null when it is not a whole one. */
export function parseAvatarId(text: string): string | null {
	const id = text.trim();
	return AVATAR_ID.test(id) ? id.toLowerCase() : null;
}

class SafeAvatar {
	busy = $state(false);

	/** Opening a badge must not replace an active settings form or discard a draft. */
	async loadBadge() {
		const owner = vrchatAuth.ownerUserId;
		if (!owner) return;
		accountSettings.reset(owner);
		if (accountSettings.settings) return;
		if (!(await accountSettings.refresh()) && owner === vrchatAuth.ownerUserId && accountSettings.error) {
			toast.error(accountSettings.error);
		}
	}

	/** Sets or replaces the safe avatar, or clears it with null, and tells whether it was saved. */
	async change(input: string | null): Promise<boolean> {
		const id = input === null ? null : parseAvatarId(input);
		if (this.busy) return false;
		if (input !== null && !id) {
			toast.error(m.safe_avatar_id_invalid());
			return false;
		}
		this.busy = true;
		const owner = vrchatAuth.ownerUserId;
		// What an earlier read or save failed with is not why this one does.
		accountSettings.error = '';
		try {
			// The account may be switched while the settings are read; the choice was not for the next one.
			const saved = (await accountSettings.refresh()) && (await accountSettings.save({ safeAvatarId: id }));
			if (saved) {
				if (id) toast.success(m.safe_avatar_saved(), { description: m.safe_avatar_description() });
				else toast.success(m.safe_avatar_cleared());
			} else if (owner === vrchatAuth.ownerUserId) {
				// Another read of the settings can end this one without an error of its own.
				toast.error(accountSettings.error || m.safe_avatar_failed());
			}
			return saved;
		} finally {
			this.busy = false;
		}
	}
}

export const safeAvatar = new SafeAvatar();
