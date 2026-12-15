/**
 * Whether a user's pop-up offers mutual friends and groups. Not for yourself, and not when your
 * account has switched shared connections off: the original hides the tab then and asks for
 * neither, since VRChat answers 403.
 */
export function showsMutualFriends(userId: string, ownerUserId: string | null | undefined, me: { hasSharedConnectionsOptOut?: boolean } | null | undefined): boolean {
	return userId !== ownerUserId && !me?.hasSharedConnectionsOptOut;
}
