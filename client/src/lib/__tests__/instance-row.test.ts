import { beforeEach, describe, expect, test, vi } from 'vitest';
import { render } from 'svelte/server';

const get = vi.hoisted(() => vi.fn());
vi.mock('../api/client.js', async (original) => ({ ...(await original<typeof import('../api/client.js')>()), api: { get, post: vi.fn() } }));

import type { Component } from 'svelte';
import { appearance } from '../settings/appearance.svelte.js';
import PersonRow from '../components/details/person-row.svelte';
import ExploreInstanceCard from '../components/explore/explore-instance-card.svelte';
import InstanceClosedWarning from '../components/instance/instance-closed-warning.svelte';
import { fetchLiveInstance, liveInstanceOf } from '../components/instance/instance-info.svelte';
import InstanceName from '../components/instance/instance-name.svelte';
import Location from '../components/instance/location.svelte';
import LocationWorld from '../components/instance/location-world.svelte';
import CalendarEventCard from '../components/tools/calendar-event-card.svelte';
import { closedInstances, instanceCatalog, instanceTags } from '../instances/instance-launch.svelte.js';
import Host from './fixtures/tooltip-render-host.svelte';

// The original's instance rows after upstream c81158dc (InstanceName, InstanceUserList,
// InstanceClosedWarning, Location's title) and the Explore Instances card of 0ab47294, as server
// renders of the port's components.

const html = <P extends Record<string, unknown>>(component: Component<P>, props: P) =>
	render(Host, { props: { component: component as unknown as Component<Record<string, unknown>>, props } }).body;
const text = (body: string) => body.replace(/<!--.*?-->/g, '').replace(/<[^>]+>/g, '');
// The badge's own text; its class list holds a ">" (Tailwind's child selectors), so tags cannot be stripped blindly.
const badge = (body: string) => body.replace(/<!--.*?-->/g, '').match(/data-slot="badge"[^]*?">([^<]*)<\/span>/)?.[1] ?? '';

beforeEach(() => {
	get.mockReset();
	get.mockRejectedValue(new Error('unknown'));
	closedInstances.clear();
	instanceTags.clear();
	instanceCatalog.categories = [];
	instanceCatalog.vibes = [];
	appearance.isAgeGatedInstancesVisible.value = false;
	appearance.showInstanceIdInLocation.value = false;
});

describe('instance name', () => {
	test('"#name" with the access type in a badge of its own, not the old "Access ⋅ #name"', () => {
		const body = html(InstanceName, { location: 'wrld_1:12345~hidden(usr_other)~region(eu)' });
		expect(body).toContain('title="#12345"');
		expect(badge(body)).toBe('Friends+');
		expect(text(body)).not.toContain('⋅');
		expect(body).toContain('flags inline-block shrink-0 eu');
		expect(body).toContain('title="Europe"');
	});

	test("the instance's display name replaces the name in the tag", () => {
		expect(html(InstanceName, { location: 'wrld_1:12345', displayName: 'Movie Night' })).toContain('title="#Movie Night"');
	});

	test('the strict lock, and the open lock on the own instance only', () => {
		const strict = html(InstanceName, { location: 'wrld_1:1~friends(usr_other)~strict', currentUserId: 'usr_me' });
		expect(strict).toContain('lucide-lock ');
		expect(strict).not.toContain('lucide-lock-open');
		const own = html(InstanceName, { location: 'wrld_1:1~friends(usr_me)', currentUserId: 'usr_me' });
		expect(own).toContain('lucide-lock-open');
		expect(own).not.toContain('lucide-lock ');
	});

	test('the world pill shows the same name and badge, and still warns of a closed instance', () => {
		closedInstances.set('wrld_1:1~group(grp_1)~groupAccessType(plus)', '2026-01-01T00:00:00.000Z');
		const body = html(LocationWorld, { location: 'wrld_1:1~group(grp_1)~groupAccessType(plus)', groupHint: 'My Group', displayName: 'Stage' });
		expect(body).toContain('title="#Stage"');
		expect(badge(body)).toBe('Group Plus');
		expect(text(body)).toContain('(My Group)');
		expect(body).toContain('lucide-triangle-alert');
	});
});

describe('closed warning', () => {
	test('nothing for an open instance, the triangle for a closed one', () => {
		expect(html(InstanceClosedWarning, { closedAt: '' })).not.toContain('lucide-triangle-alert');
		expect(html(InstanceClosedWarning, { closedAt: undefined })).not.toContain('lucide-triangle-alert');
		expect(html(InstanceClosedWarning, { closedAt: '2026-01-01T00:00:00.000Z' })).toContain('lucide-triangle-alert');
	});

	test('a location shows it unless the row shows it elsewhere', () => {
		closedInstances.set('wrld_1:1', '2026-01-01T00:00:00.000Z');
		expect(html(Location, { location: 'wrld_1:1', hint: 'World' })).toContain('lucide-triangle-alert');
		expect(html(Location, { location: 'wrld_1:1', hint: 'World', excludeClosedWarning: true })).not.toContain('lucide-triangle-alert');
	});
});

describe('location title', () => {
	test('the text is titled with all of it: world, access and group', () => {
		expect(html(Location, { location: 'wrld_1:12345~group(grp_1)', hint: 'Great World', grouphint: 'My Group' })).toContain('title="Great World · Group (My Group)"');
	});

	test('the instance id is part of the title only while it is shown', () => {
		expect(html(Location, { location: 'wrld_1:12345', hint: 'Great World' })).toContain('title="Great World · Public"');
		appearance.showInstanceIdInLocation.value = true;
		expect(html(Location, { location: 'wrld_1:12345', hint: 'Great World' })).toContain('title="Great World · Public · #12345"');
	});

	test('a group the row leaves out is left out of the title', () => {
		expect(html(Location, { location: 'wrld_1:12345~group(grp_1)', hint: 'Great World', grouphint: 'My Group', excludeGroupName: true })).toContain('title="Great World · Group"');
	});
});

describe('user list row', () => {
	test('the creator wears a yellow crown and nobody else does', () => {
		const creator = html(PersonRow, { userId: 'usr_a', name: 'Alice', creator: true, fill: true });
		expect(creator).toContain('lucide-crown');
		expect(creator).toContain('text-yellow-500');
		expect(text(creator)).toContain('Alice');
		expect(html(PersonRow, { userId: 'usr_b', name: 'Bob', fill: true })).not.toContain('lucide-crown');
	});

	test('in the grid a row fills its column, elsewhere it keeps its width', () => {
		expect(html(PersonRow, { userId: 'usr_a', name: 'Alice', fill: true })).not.toContain('w-[167px]');
		expect(html(PersonRow, { userId: 'usr_a', name: 'Alice' })).toContain('w-[167px]');
	});
});

describe("an instance's info", () => {
	test('an instance a list already carries is shown as it is, with no request', async () => {
		const given = { location: 'wrld_1:1', userCount: 12, capacity: 40 };
		expect(await liveInstanceOf('usr_me', 'wrld_1:1', given)).toEqual({ instance: given });
		expect(get).not.toHaveBeenCalled();
	});

	test('refresh bypasses the selected room cache and reports failures to the caller', async () => {
		const location = 'wrld_live:1';
		const answer = { instance: { userCount: 4 }, lastJoinedAt: '2026-01-01T00:00:00Z' };
		get.mockResolvedValueOnce(answer).mockRejectedValueOnce(new Error('Unavailable'));
		expect(await liveInstanceOf('usr_me', location)).toEqual(answer);
		await expect(fetchLiveInstance('usr_me', location, true)).rejects.toThrow('Unavailable');
		expect(get).toHaveBeenLastCalledWith('/1/accounts/usr_me/instances/live', { location, refresh: true });
		expect(get).toHaveBeenCalledTimes(2);
	});

	test('without one the instance is asked for', async () => {
		get.mockResolvedValue({ instance: { userCount: 3 } });
		expect(await liveInstanceOf('usr_me', 'wrld_1:2')).toEqual({ instance: { userCount: 3 } });
		expect(get).toHaveBeenCalledTimes(1);
		expect(get.mock.calls[0][0]).toBe('/1/accounts/usr_me/instances/live');
	});
});

describe('explore instance card', () => {
	const instance = {
		id: 'wrld_1:1~group(grp_1)~groupAccessType(public)~region(jp)',
		location: 'wrld_1:1~group(grp_1)~groupAccessType(public)~region(jp)',
		world: { name: 'Great World', thumbnailImageUrl: 'https://example.invalid/world.png' },
		displayName: 'Stage One',
		ownerId: 'grp_1',
		ownerName: 'Explorers',
		ownerIconUrl: 'https://example.invalid/group.png',
		categoryId: 'icat_music',
		vibeIds: ['ivib_chill'],
		dominantLanguage: 'jpn',
		userCount: 20,
		capacity: 40,
		userIcons: ['https://example.invalid/a.png', 'https://example.invalid/b.png']
	};

	test('the world, access, language, owner, display name, users and vibes are drawn from the shelf alone', () => {
		instanceCatalog.categories = [{ id: 'icat_music', name: 'Music', iconUrl: 'vrchat://category_music_shows' }];
		instanceCatalog.vibes = [{ id: 'ivib_chill', title: 'Chill' }];

		const body = html(ExploreInstanceCard, { instance, friendNames: ['Alice'] });
		const shown = text(body);

		expect(shown).toContain('Great World');
		expect(shown).toContain('Group Public');
		expect(shown).toContain('jpn');
		expect(shown).toContain('Explorers');
		expect(shown).toContain('Stage One');
		expect(shown).toContain('+18');
		expect(shown).toContain('Chill');
		expect(body).toContain('data-icon="ri-music-2-line"');
		expect(body).toContain('flags shrink-0 jp');
		expect(body).toContain('title="Alice"');
		expect(get).not.toHaveBeenCalled();
	});

	test('an instance with no picture, owner or users shows none of them', () => {
		const body = html(ExploreInstanceCard, { instance: { id: 'wrld_2:2', location: 'wrld_2:2', world: { name: 'Plain World' } } });
		expect(text(body)).toContain('Plain World');
		expect(body).toContain('lucide-image');
		expect(body).not.toContain('rounded-full border-2');
		expect(text(body)).not.toContain('+');
		expect(get).not.toHaveBeenCalled();
	});
});

describe('calendar event card', () => {
	const event = {
		id: 'cal_1',
		ownerId: 'grp_1',
		title: 'Meetup',
		description: null,
		imageUrl: null,
		category: null,
		accessType: 'public',
		seriesId: null,
		interestedUserCount: 0,
		closeInstanceAfterEndMinutes: 0,
		startsAt: '2026-12-01T18:00:00.000Z',
		endsAt: '2026-12-01T19:00:00.000Z',
		createdAt: null
	};
	const card = (over: Record<string, unknown>) => html(CalendarEventCard, { event: { ...event, ...over }, mode: 'timeline' as const, onfollow: () => {}, onmessage: () => {} });

	test("an event without a banner shows its group's icon", () => {
		const body = card({ ownerIconUrl: 'https://example.invalid/group-icon.png' });
		expect(body).toContain('group-icon.png');
		expect(body).not.toContain('lucide-image');
	});

	test('with no icon either it shows the placeholder, and with a banner the banner', () => {
		expect(card({})).toContain('lucide-image');
		const withBanner = card({ imageUrl: 'https://example.invalid/banner.png', ownerIconUrl: 'https://example.invalid/group-icon.png' });
		expect(withBanner).toContain('banner.png');
		expect(withBanner).not.toContain('group-icon.png');
	});
});
