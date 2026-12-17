import { fileIdOf } from '#lib/agent/cache.js';
import { avatarProviders } from './avatar-providers.js';
import { api } from '#lib/api/client.js';
import { userDialog } from '#lib/people/user-dialog.svelte.js';
import { ownPath, vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

export type AvatarLookup = { avatarId?: string | null; ownerId?: string | null; avatarName?: string | null };

export const lookupAvatar = (imageUrl: string, userId?: string) => api.get<AvatarLookup>(ownPath('/avatars/lookup'), { imageUrl, userId });

/**
 * What a lookup leads to: the avatar, else its owner unless that is the wearer, else a warning.
 * One of the account's own uploads the server could not find is the original's "Own avatar not found".
 */
export function avatarLookupOutcome(lookup: AvatarLookup, wearerId: string | undefined, ownId: string | undefined): { avatarId: string } | { ownerId: string } | { warning: string } {
	if (lookup.avatarId) return { avatarId: lookup.avatarId };
	if (lookup.ownerId && ownId && lookup.ownerId === ownId && wearerId !== ownId) return { warning: 'Own avatar not found' };
	if (lookup.ownerId && lookup.ownerId !== wearerId) return { ownerId: lookup.ownerId };
	return { warning: 'Avatar is private or not found' };
}

type RemoteAvatar = { id?: string; imageUrl?: string; thumbnailImageUrl?: string; authorId?: string; name?: string };

// As in lookupAvatarByImageFileId, try every file endpoint before the more
// expensive author listings. An unsupported query should not stop the next provider.
async function remoteAvatar(fileId: string, account: string, ownerId?: string | null): Promise<AvatarLookup | undefined> {
	const providers = avatarProviders();
	for (const query of ownerId ? [{ fileId }, { authorId: ownerId }] : [{ fileId }]) {
		for (const provider of providers) {
			if (vrchatAuth.ownerUserId !== account) return;
			try {
				const rows = await api.get<RemoteAvatar[]>(ownPath('/search/avatars'), { provider, ...query });
				for (const row of rows) {
					if (!row?.id?.startsWith('avtr_')) continue;
					const image = row.imageUrl || row.thumbnailImageUrl;
					if (image ? fileIdOf(image) !== fileId : !query.fileId) continue;
					return { avatarId: row.id, avatarName: row.name, ownerId: row.authorId };
				}
			} catch {
				continue;
			}
		}
	}
}

/**
 * The original's showAvatarAuthorDialog: opens the avatar a picture shows, or failing that its owner.
 * Returns what to tell the user when neither can be opened.
 */
export async function openAvatarFromImage(imageUrl: string, userId?: string, ownerId?: string | null, resolved?: (lookup: AvatarLookup) => void): Promise<string | undefined> {
	const account = vrchatAuth.ownerUserId;
	const local = await lookupAvatar(imageUrl, userId);
	if (!account || account !== vrchatAuth.ownerUserId) return;
	const owner = local.ownerId || ownerId;
	const fileId = fileIdOf(imageUrl);
	const found = !local.avatarId && fileId && owner !== account ? await remoteAvatar(fileId, account, owner) : undefined;
	if (account !== vrchatAuth.ownerUserId) return;
	const lookup = { avatarId: local.avatarId || found?.avatarId, avatarName: local.avatarName || found?.avatarName, ownerId: owner || found?.ownerId };
	resolved?.(lookup);
	const outcome = avatarLookupOutcome(lookup, userId, account);
	if ('avatarId' in outcome) userDialog.openAvatar(outcome.avatarId);
	else if ('ownerId' in outcome) userDialog.open(outcome.ownerId);
	else return outcome.warning;
	return undefined;
}
