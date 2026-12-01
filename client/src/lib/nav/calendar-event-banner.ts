// What stands at the top of a calendar event card, as the original's GroupCalendarEventCard decides
// it: the event's banner (its own image, else its group's banner) while it loads, else the owning
// group's icon when the event came with one (upstream 0ab47294), else a plain placeholder.
export type EventBanner = { kind: 'banner' | 'owner-icon'; url: string } | { kind: 'placeholder' };

export function eventBanner(
	event: { imageUrl?: string | null; ownerIconUrl?: string | null },
	group: { bannerUrl?: string | null } | undefined,
	bannerFailed: boolean
): EventBanner {
	const bannerUrl = event.imageUrl || group?.bannerUrl || '';
	if (bannerUrl && !bannerFailed) return { kind: 'banner', url: bannerUrl };
	if (event.ownerIconUrl) return { kind: 'owner-icon', url: event.ownerIconUrl };
	return { kind: 'placeholder' };
}
