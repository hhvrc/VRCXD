import type { UserBadge } from '#lib/api/types.js';

/**
 * The badges a profile shows, as the original's UserSummaryHeader does: the public profile's list in
 * the order VRChat gave it, hidden ones included (greyed), and the stored copy of the user until the
 * profile has loaded. VRChat itself leaves the hidden ones out for everyone but the owner.
 */
export function profileBadges(profileBadges: UserBadge[] | null | undefined, storedBadges: UserBadge[] | null | undefined): UserBadge[] {
	return profileBadges ?? storedBadges ?? [];
}

/** The tooltip of a badge: its name, and "(Hidden)" after it for one the owner hid. */
export function badgeTitle(badge: Pick<UserBadge, 'badgeName' | 'hidden'>): string {
	return badge.hidden ? `${badge.badgeName} (Hidden)` : badge.badgeName;
}
