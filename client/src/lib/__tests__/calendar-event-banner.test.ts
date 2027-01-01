import { describe, expect, test } from 'vitest';
import { eventBanner } from '../nav/calendar-event-banner.js';

// The original's GroupCalendarEventCard: what stands at the top of an event's card (upstream 0ab47294).
describe('a calendar event card banner', () => {
	test("the event's own image, else its group's banner", () => {
		expect(eventBanner({ imageUrl: 'https://example.invalid/event.png', ownerIconUrl: 'https://example.invalid/icon.png' }, { bannerUrl: 'https://example.invalid/group.png' }, false)).toEqual({ kind: 'banner', url: 'https://example.invalid/event.png' });
		expect(eventBanner({ imageUrl: null }, { bannerUrl: 'https://example.invalid/group.png' }, false)).toEqual({ kind: 'banner', url: 'https://example.invalid/group.png' });
	});

	test("with no banner the owning group's icon stands in", () => {
		expect(eventBanner({ imageUrl: null, ownerIconUrl: 'https://example.invalid/icon.png' }, undefined, false)).toEqual({ kind: 'owner-icon', url: 'https://example.invalid/icon.png' });
		expect(eventBanner({ ownerIconUrl: 'https://example.invalid/icon.png' }, { bannerUrl: '' }, false)).toEqual({ kind: 'owner-icon', url: 'https://example.invalid/icon.png' });
	});

	test('a banner that failed to load gives way to the icon too', () => {
		expect(eventBanner({ imageUrl: 'https://example.invalid/broken.png', ownerIconUrl: 'https://example.invalid/icon.png' }, undefined, true)).toEqual({ kind: 'owner-icon', url: 'https://example.invalid/icon.png' });
	});

	test('with neither there is the plain placeholder', () => {
		expect(eventBanner({}, undefined, false)).toEqual({ kind: 'placeholder' });
		expect(eventBanner({ imageUrl: 'https://example.invalid/broken.png' }, undefined, true)).toEqual({ kind: 'placeholder' });
		expect(eventBanner({ imageUrl: null, ownerIconUrl: null }, { bannerUrl: null }, false)).toEqual({ kind: 'placeholder' });
	});
});
