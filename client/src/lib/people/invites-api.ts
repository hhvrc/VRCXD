import { api } from '#lib/api/client.js';
import { ownPath } from '#lib/api/vrchat-auth.svelte.js';
import { parseLocation } from '#lib/instances/location.js';
import { worldNames } from '#lib/people/names.svelte.js';

// The invite, invite request and boop requests (server/API/Controller/Users: UserActions and
// InvitePhotos), in one place so the menus and dialogs that send them do not each build the paths
// and bodies. The original's notificationRequest.sendInvite, sendInvitePhoto, sendRequestInvite,
// sendRequestInvitePhoto and sendBoop.

const user = (userId: string) => encodeURIComponent(userId);

/** What an invite carries besides where to: one of the account's invite messages, and a picture (VRC+). */
export type InviteExtras = { messageSlot?: number; photo?: Blob | null };

/**
 * Invite a user to an instance. `worldName` is the world's name, which VRChat shows in the
 * invite; with a picture the invite goes as a form, as the original's sendInvitePhoto.
 */
export function sendInvite(userId: string, location: string, worldName: string, { messageSlot, photo }: InviteExtras = {}): Promise<unknown> {
	if (!photo) return api.post(ownPath(`/invites/${user(userId)}`), { location, worldName, messageSlot: messageSlot ?? null });
	const form = new FormData();
	form.append('image', photo, 'image.png');
	form.append('location', location);
	form.append('worldName', worldName);
	if (messageSlot !== undefined) form.append('messageSlot', String(messageSlot));
	return api.upload(ownPath(`/invites/${user(userId)}/photo`), form);
}

/**
 * Invite a user to an instance of which only the location is at hand: the account's own, from a
 * friend's menu or in answer to an invite request. The world is looked up for its name first, as
 * the original's friendInvite and handleInvite fetch it for `args.ref.name`; VRChat shows that
 * name in the invite, so the world id must never stand in for it. The original sends nothing when
 * the world cannot be fetched; here the invite still goes, with no name, as the user menu's does.
 */
export async function inviteToLocation(userId: string, location: string, extras?: InviteExtras): Promise<unknown> {
	const worldName = await worldNames.load(parseLocation(location).worldId);
	return sendInvite(userId, location, worldName ?? '', extras);
}

/** Ask a user for an invite, plain or with one of the account's request messages and a picture. */
export function requestInvite(userId: string, request?: { requestSlot: number; photo?: Blob | null }): Promise<unknown> {
	if (!request) return api.post(ownPath(`/invite-requests/${user(userId)}`), {});
	if (!request.photo) return api.post(ownPath(`/invite-requests/${user(userId)}`), { requestSlot: request.requestSlot });
	const form = new FormData();
	form.append('image', request.photo, 'image.png');
	form.append('requestSlot', String(request.requestSlot));
	return api.upload(ownPath(`/invite-requests/${user(userId)}/photo`), form);
}

/** Boop a user, with an emoji or (an empty choice) without one. */
export function sendBoop(userId: string, emoji?: string | null): Promise<unknown> {
	return api.post(ownPath(`/users/${user(userId)}/boop`), { emojiId: emoji || null });
}
