import { beforeEach, describe, expect, test, vi } from 'vitest';
import { render } from 'svelte/server';
import type { Component } from 'svelte';

// Upstream issues and PRs about the friends sidebar, the groups sidebar, the avatars page and bio
// changes, as the port's modules and components draw them (server renders, no browser).

const get = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/client.js', async (original) => ({ ...(await original<typeof import('#lib/api/client.js')>()), api: { get, post: vi.fn() } }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));

const { default: Host } = await import('./fixtures/tooltip-render-host.svelte');
const { default: FriendsPanel } = await import('../components/sidebar/friends-panel.svelte');
const { default: GroupsPanel } = await import('../components/sidebar/groups-panel.svelte');
const { default: MyAvatarCard } = await import('../components/avatars/my-avatar-card.svelte');
const { sidebarData } = await import('../people/sidebar-data.svelte.js');
const { sidebarSettings } = await import('../settings/sidebar-settings.svelte.js');
const { appearance } = await import('../settings/appearance.svelte.js');
const { formatDifference } = await import('../helpers/format.js');

type Friend = import('../api/types.js').Friend;

const html = <P extends Record<string, unknown>>(component: Component<P>, props: P) =>
	render(Host, { props: { component: component as unknown as Component<Record<string, unknown>>, props } }).body;

const named = (name: string, location = 'private', fields: Partial<Friend> = {}) =>
	({ friendNumber: 1, friendsSince: '', userId: `usr_${name}`, displayName: `Friend_${name}`, trustLevel: '', state: 'online', status: 'active', location, ...fields }) as Friend;

beforeEach(() => {
	get.mockReset();
	get.mockResolvedValue([]);
	sidebarSettings.groupByInstance.value = true;
	sidebarSettings.hideSameInstance.value = false;
	sidebarSettings.sameInstanceAboveFavorites.value = false;
	sidebarSettings.divideByFriendGroup.value = true;
});

/** The friends sidebar as text, top to bottom: each section header with its count, then the names. */
function panel(friends: Friend[]) {
	sidebarData.friends = friends;
	try {
		const text = html(FriendsPanel, {}).replace(/<!--.*?-->/gs, '').replace(/<[^>]+>/g, '\n').replace(/&nbsp;|&horbar;|―/g, ' ');
		return [...text.matchAll(/\b(SAME INSTANCE|ONLINE|ACTIVE|OFFLINE|Friend_\w+)\b\s*(\d+)?/g)].map(([, word, count]) => (count ? `${word} ${count}` : word));
	} finally {
		sidebarData.friends = [];
	}
}

// The sidebar listed friends in no useful order. With Group by Instance on, friends who share an
// instance are one block each, the one with the most friends first.
describe('upstream #1069 #1087 the friends sidebar groups friends by the instance they share', () => {
	test('the instance with the most friends comes first, and a friend alone in one is not grouped', () => {
		const rows = panel([named('ann', 'wrld_a:1'), named('bea', 'wrld_b:2'), named('cat', 'wrld_a:1'), named('dot', 'wrld_b:2'), named('eve', 'wrld_b:2'), named('fay', 'wrld_c:3')]);
		const same = rows.slice(rows.indexOf('SAME INSTANCE 2') + 1, rows.indexOf('ONLINE 6'));
		expect(same).toEqual(['Friend_bea', 'Friend_dot', 'Friend_eve', 'Friend_ann', 'Friend_cat']);
		expect(same).not.toContain('Friend_fay');
	});
});

// Grouping by instance took the friends out of the list below. They are listed there too unless
// Hide Friends in Same Instance is on.
describe('upstream #1119 grouped friends are still listed with all the others', () => {
	test('a friend in a shared instance is under Same Instance and under Online, until hiding them is switched on', () => {
		const friends = [named('ann', 'wrld_a:1'), named('bea', 'wrld_a:1'), named('cat', 'private')];
		expect(panel(friends)).toEqual(['SAME INSTANCE 1', 'Friend_ann', 'Friend_bea', 'ONLINE 3', 'Friend_ann', 'Friend_bea', 'Friend_cat']);
		sidebarSettings.hideSameInstance.value = true;
		expect(panel(friends)).toEqual(['SAME INSTANCE 1', 'Friend_ann', 'Friend_bea', 'ONLINE 1', 'Friend_cat']);
	});
});

// Age-gated instances cannot be joined by someone who is not age verified, so the Display setting
// hides them from the groups sidebar instead of listing them.
describe('upstream #1035 #1188 #1195 the groups sidebar and Show Age-Gated Instances', () => {
	const instance = (groupId: string, ageGate: boolean) => ({ location: `wrld_${groupId}:1~group(${groupId})${ageGate ? '~ageGate' : ''}`, groupId, groupName: `Group_${groupId}`, userCount: 3, capacity: 40, ageGate });
	const names = () => {
		sidebarData.groupInstances = [instance('grp_open', false), instance('grp_gated', true)];
		try {
			const text = html(GroupsPanel, {}).replace(/<!--.*?-->/gs, '');
			return [...text.matchAll(/<span>(Group_\w+)<\/span> <span class="ml-1.5 font-normal">/g)].map(([, name]) => name);
		} finally {
			sidebarData.groupInstances = [];
		}
	};

	test('an age-gated instance is listed only while age-gated instances are shown', () => {
		appearance.isAgeGatedInstancesVisible.value = true;
		expect(names()).toEqual(['Group_grp_open', 'Group_grp_gated']);
		appearance.isAgeGatedInstancesVisible.value = false;
		expect(names()).toEqual(['Group_grp_open']);
		appearance.isAgeGatedInstancesVisible.value = true;
	});
});

// People wanted to see which of their avatars are Quest or iOS builds without opening each one.
describe('upstream #1091 the avatars page marks the platforms of an avatar', () => {
	const card = (platforms: string[]) =>
		html(MyAvatarCard, { item: { avatar: { id: 'avtr_1', name: 'Avi', platforms, thumbnailImageUrl: '' }, tags: [], isCurrent: false }, onclick: () => {}, onaction: () => {} } as never);

	test('a dot for each platform it is built for once it is more than PC alone', () => {
		const pcOnly = card(['standalonewindows']);
		expect(pcOnly).not.toContain('bg-platform-quest');
		expect(pcOnly).not.toContain('bg-platform-ios');
		const both = card(['standalonewindows', 'android']);
		expect(both).toContain('bg-platform-pc');
		expect(both).toContain('bg-platform-quest');
		expect(card(['ios'])).toContain('bg-platform-ios');
	});
});

// Bio changes showed the old and new text apart, which is hard to compare in a long bio. One text
// now shows the removed words struck and the added ones marked, in place.
describe('upstream #1060 #1064 a bio change is one text with the changes in place', () => {
	test('removed and added words sit in the same line, marked as the original marks them', () => {
		expect(formatDifference('keep old words', 'keep new words')).toBe(
			'keep <span class="x-text-removed">old</span> <span class="x-text-added">new</span> words'
		);
	});

	test('a line break stays one, and html in a bio is escaped', () => {
		const out = formatDifference('one\ntwo', 'one\n<b>two</b>');
		expect(out).toContain('<br>');
		expect(out).not.toContain('<b>');
	});
});
