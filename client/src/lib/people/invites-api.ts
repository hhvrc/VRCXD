import { api } from '#lib/api/client.js';
import { ownPath } from '#lib/api/vrchat-auth.svelte.js';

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
