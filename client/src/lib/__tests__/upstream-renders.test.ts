import { beforeEach, describe, expect, test, vi } from 'vitest';
import { render } from 'svelte/server';
import type { Component } from 'svelte';

// Upstream issues and PRs whose behaviour is what a component draws, as server renders.

const get = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/client.js', async (original) => ({ ...(await original<typeof import('#lib/api/client.js')>()), api: { get, post: vi.fn() } }));
vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));

const { default: Host } = await import('./fixtures/tooltip-render-host.svelte');
const { default: FriendItem } = await import('../components/sidebar/friend-item.svelte');
const { default: FriendLocationCard } = await import('../components/instance/friend-location-card.svelte');
const { default: IconFrame } = await import('../components/cosmetics/icon-frame.svelte');
const { default: ProfileEffect } = await import('../components/cosmetics/profile-effect.svelte');
const { recentActions } = await import('../api/recent-actions.svelte.js');
const { appearance } = await import('../settings/appearance.svelte.js');
const { default: AvatarInfo } = await import('../components/details/avatar-info.svelte');
const { default: FriendsPanel } = await import('../components/sidebar/friends-panel.svelte');
const { sidebarData } = await import('../people/sidebar-data.svelte.js');
const { sidebarSettings } = await import('../settings/sidebar-settings.svelte.js');
const { default: DateCell } = await import('../components/common/date-cell.svelte');
const { default: VrTab } = await import('../components/settings/vr-tab.svelte');
const { default: NotificationsTab } = await import('../components/settings/notifications-tab.svelte');
const { default: GroupInfoTab } = await import('../components/group/group-info-tab.svelte');
const { accountSettings } = await import('../settings/account-settings.svelte.js');
const { notySettings } = await import('../notifications/noty.svelte.js');
const { m } = await import('../paraglide/messages.js');

type Friend = import('../api/types.js').Friend;

const html = <P extends Record<string, unknown>>(component: Component<P>, props: P) =>
	render(Host, { props: { component: component as unknown as Component<Record<string, unknown>>, props } }).body;

const friend = (fields: Partial<Friend> = {}): Friend =>
	({ friendNumber: 1, friendsSince: '', userId: 'usr_a', displayName: 'Alice', trustLevel: '', state: 'online', status: 'active', location: 'private', ...fields }) as Friend;

beforeEach(() => {
	get.mockReset();
	get.mockResolvedValue([]);
});

// Whether someone was already invited took opening two menus per friend to find out.
describe('upstream #1920 #1944 #809 the recent invite clock in the friends sidebar', () => {
	const clock = /lucide-clock/;

	test('a friend invited or asked for an invite just now has a clock by their name, others none', () => {
		recentActions.enabled = true;
		recentActions.noteRequest('POST', '/1/accounts/usr_me/invites/usr_invited');
		recentActions.noteRequest('POST', '/1/accounts/usr_me/invite-requests/usr_asked');
		expect(html(FriendItem, { friend: friend({ userId: 'usr_invited' }) })).toMatch(clock);
		expect(html(FriendItem, { friend: friend({ userId: 'usr_asked', nickname: 'Al' }) })).toMatch(clock);
		expect(html(FriendItem, { friend: friend({ userId: 'usr_other' }) })).not.toMatch(clock);
	});

	test('no clock with Recent Action Icon switched off', () => {
		recentActions.noteRequest('POST', '/1/accounts/usr_me/invites/usr_invited');
		recentActions.enabled = false;
		expect(html(FriendItem, { friend: friend({ userId: 'usr_invited' }) })).not.toMatch(clock);
	});
});

// Friends active on the website looked offline on Friends Locations until their profile was opened.
describe('upstream #1732 an active friend on a Friends Locations card', () => {
	test('has the active dot of their status as the card is first drawn', () => {
		const card = (fields: Partial<Friend>) => html(FriendLocationCard, { friend: friend({ location: 'offline', ...fields }), showLocation: false });
		expect(card({ state: 'active', status: 'active' })).toMatch(/friend-card__dot--active(?!-)/);
		expect(card({ state: 'active', status: 'join me' })).toContain('friend-card__dot--active-joinme');
		expect(card({ state: 'offline', status: 'join me' })).toContain('friend-card__dot--offline');
	});
});

// Public and private avatars had locks that could not be told apart in a headset. Only your own
// upload has a lock now, so its presence carries the meaning and no colour does.
describe('upstream #1494 the avatar lock', () => {
	test('is drawn for the wearer’s own upload and for nothing else', () => {
		const avatar = (ownerId: string) => html(AvatarInfo, { imageUrl: 'https://img/avatar', userId: 'usr_a', ownerId, avatarName: 'Cat' });
		expect(avatar('usr_a')).toContain('lucide-lock');
		expect(avatar('usr_b')).toContain('Cat');
		expect(avatar('usr_b')).not.toContain('lucide-lock');
	});
});

// The Active section of the friends sidebar was the only one that started folded.
describe('upstream #1848 the Active friends section', () => {
	test('is open until it has been folded', () => {
		sidebarData.friends = [friend({ userId: 'usr_web', displayName: 'Webby', state: 'active' })];
		try {
			expect(html(FriendsPanel, {})).toContain('Webby');
		} finally {
			sidebarData.friends = [];
		}
	});
});

// The original's user dialog gained VRChat's Profile Effects and Icon Frames.
describe('upstream #1857 profile effects and icon frames', () => {
	const template = (id: string, url: string) => ({ id, assets: [{ type: 'base', url }] });

	test('a user’s effect and frame are drawn once VRChat’s templates are read, and only theirs', async () => {
		get.mockImplementation(async (path: string) =>
			path.endsWith('/iconFrame') ? [template('invt_frame', 'https://img/frame')] : path.endsWith('/profileEffect') ? [template('invt_effect', 'https://img/effect')] : []
		);
		appearance.displayVRCProfileCosmetics.value = true;
		const frame = () => html(IconFrame, { iconFrame: 'invt_frame' });
		const effect = () => html(ProfileEffect, { profileEffect: 'invt_effect' });
		frame();
		effect();
		await vi.waitFor(() => expect(frame()).toContain('frame'));
		await vi.waitFor(() => expect(effect()).toContain('<img'));
		expect(frame()).toContain('<img');
		expect(html(IconFrame, { iconFrame: 'invt_unknown' })).not.toContain('<img');
		expect(html(ProfileEffect, { profileEffect: null })).not.toContain('<img');

		appearance.displayVRCProfileCosmetics.value = false;
		expect(frame()).not.toContain('<img');
		expect(effect()).not.toContain('<img');
	});
});

/** The friends sidebar as text, top to bottom: each section header with its count, then its names. */
function panel(state: { friends: Friend[]; groups?: { key: string; name: string; members: string[] }[]; picked?: string[]; playing?: { location: string; playerIds: string[] } }) {
	sidebarData.friends = state.friends;
	sidebarData.groups = (state.groups ?? []).map((g) => ({ ...g, members: new Set(g.members) }));
	sidebarData.gameInstance = { location: state.playing?.location ?? null, playerIds: new Set(state.playing?.playerIds) };
	sidebarSettings.favoriteGroups = state.picked ?? [];
	try {
		const text = html(FriendsPanel, {}).replace(/<!--.*?-->/gs, '').replace(/<[^>]+>/g, '\n').replace(/&nbsp;|&horbar;|―/g, ' ');
		return [...text.matchAll(/\b(FAVORITES|SAME INSTANCE|ONLINE|ACTIVE|OFFLINE|Besties|Work|Friend_\w+)\b\s*(\d+|⭐)?/g)].map(([, word, extra]) => (extra ? `${word} ${extra}` : word));
	} finally {
		sidebarData.friends = [];
		sidebarData.groups = [];
		sidebarData.gameInstance = { location: null, playerIds: new Set() };
		sidebarSettings.favoriteGroups = [];
	}
}

const named = (name: string, location = 'private', fields: Partial<Friend> = {}) => friend({ userId: `usr_${name}`, displayName: `Friend_${name}`, location, ...fields });
const HERE = 'wrld_here:1';

function sidebarDefaults() {
	sidebarSettings.groupByInstance.value = true;
	sidebarSettings.hideSameInstance.value = false;
	sidebarSettings.sameInstanceAboveFavorites.value = false;
	sidebarSettings.divideByFriendGroup.value = true;
}

const GROUPS = [
	{ key: 'friend:group_0', name: 'Besties', members: ['usr_ann', 'usr_gone'] },
	{ key: 'local:Work', name: 'Work', members: ['usr_bea'] }
];

// Favorite friends were one long list, with no telling which favorite group each was in.
describe('upstream #1096 favorite friends under their favorite group', () => {
	beforeEach(sidebarDefaults);

	test('each group has its own heading and count, local groups too, and one list again when switched off', () => {
		const friends = [named('ann'), named('bea'), named('cat')];
		expect(panel({ friends, groups: GROUPS })).toEqual(['FAVORITES 2', 'Besties 1', 'Friend_ann', 'Work 1', 'Friend_bea', 'ONLINE 1', 'Friend_cat']);
		sidebarSettings.divideByFriendGroup.value = false;
		expect(panel({ friends, groups: GROUPS })).toEqual(['FAVORITES 2', 'Friend_ann', 'Friend_bea', 'ONLINE 1', 'Friend_cat']);
	});
});

// Users wanted the favorites in the friends list grouped by their favorite group, not one global Favorites.
describe('upstream #132 #763 #1030 favorite friends are grouped by their favorite group in the sidebar', () => {
	beforeEach(sidebarDefaults);

	test('each favorite group, VRChat\'s and local, is its own block; a friend in none is under Online', () => {
		const rows = panel({ friends: [named('ann'), named('bea'), named('cat')], groups: GROUPS });
		expect(rows).toEqual(['FAVORITES 2', 'Besties 1', 'Friend_ann', 'Work 1', 'Friend_bea', 'ONLINE 1', 'Friend_cat']);
	});
});

// A group picked to be left out still took part: friends sat in the wrong section or were gone.
describe('upstream #1101 only the favorite groups picked sort friends to the top', () => {
	beforeEach(sidebarDefaults);

	test('a friend of a group that is not picked is listed with the others', () => {
		expect(panel({ friends: [named('ann'), named('bea')], groups: GROUPS, picked: ['friend:group_0'] })).toEqual(['FAVORITES 1', 'Besties 1', 'Friend_ann', 'ONLINE 1', 'Friend_bea']);
	});
});

// A favorite friend showed both under Favorites and again in the list below, and a group whose
// friends had all gone offline left its heading behind.
describe('upstream #1104 a favorite friend is listed once', () => {
	beforeEach(sidebarDefaults);

	test('online ones only under Favorites, offline ones only under Offline, and empty groups are not drawn', () => {
		const rows = panel({ friends: [named('ann'), named('bea', 'offline', { state: 'offline' })], groups: GROUPS });
		expect(rows).toEqual(['FAVORITES 1', 'Besties 1', 'Friend_ann', 'OFFLINE 1', 'Friend_bea']);
	});
});

// Favorite friends and the others in one instance were grouped apart, and nothing marked which
// were favorites once they were together.
describe('upstream #1097 friends in one instance are one group, favorites or not', () => {
	beforeEach(sidebarDefaults);

	test('a favorite and another friend share the instance block, the favorite with a star', () => {
		const rows = panel({ friends: [named('ann', HERE), named('cat', HERE)], groups: GROUPS });
		expect(rows.slice(0, 2)).toEqual(['FAVORITES 1', 'Besties 1']);
		expect(rows.indexOf('SAME INSTANCE 1')).toBeGreaterThan(0);
		expect(rows.slice(rows.indexOf('SAME INSTANCE 1') + 1, rows.indexOf('ONLINE 1'))).toEqual(['Friend_ann ⭐', 'Friend_cat']);
	});
});

// With Group by Instance off, friends who shared an instance were not in the sidebar at all.
describe('upstream #1102 Group by Instance switched off loses nobody', () => {
	beforeEach(sidebarDefaults);

	test('friends in one instance are in their usual sections, even with hiding them switched on', () => {
		sidebarSettings.groupByInstance.value = false;
		sidebarSettings.hideSameInstance.value = true;
		expect(panel({ friends: [named('ann', HERE), named('cat', HERE), named('dot', HERE)], groups: GROUPS })).toEqual([
			'FAVORITES 1', 'Besties 1', 'Friend_ann', 'ONLINE 2', 'Friend_cat', 'Friend_dot'
		]);
	});
});

// Hiding the friends of Same Instance from the other sections hid every friend in a private world.
describe('upstream #1210 Hide Friends in Same Instance leaves unrelated private friends', () => {
	beforeEach(sidebarDefaults);

	test('a private friend elsewhere stays listed, one the game log has here does not', () => {
		sidebarSettings.hideSameInstance.value = true;
		const rows = panel({
			friends: [named('cat', HERE), named('dot', HERE), named('eve'), named('fay')],
			playing: { location: HERE, playerIds: ['usr_fay'] }
		});
		expect(rows).toEqual(['SAME INSTANCE 1', 'Friend_cat', 'Friend_dot', 'Friend_fay', 'ONLINE 1', 'Friend_eve']);
	});
});

// The Same Instance section was always below the favorites, out of sight in a small window.
describe('upstream #1238 Same Instance can go above Favorites', () => {
	beforeEach(sidebarDefaults);

	test('the switch moves the section to the top', () => {
		const friends = [named('ann'), named('cat', HERE), named('dot', HERE)];
		expect(panel({ friends, groups: GROUPS })[0]).toBe('FAVORITES 1');
		sidebarSettings.sameInstanceAboveFavorites.value = true;
		expect(panel({ friends, groups: GROUPS }).slice(0, 4)).toEqual(['SAME INSTANCE 1', 'Friend_cat', 'Friend_dot', 'FAVORITES 1']);
	});
});

// Sidebar pictures were loaded at full size.
describe('upstream #1183 sidebar pictures are asked for at icon size', () => {
	test('a friend’s picture is the 128px rendition', () => {
		const out = html(FriendItem, { friend: friend({ thumbnailImageUrl: 'https://api.vrchat.cloud/api/1/image/file_0e8c4e32-7444-44ea-ade4-313c010d4bae/3/1024' }) });
		expect(out).toContain(encodeURIComponent('/file_0e8c4e32-7444-44ea-ade4-313c010d4bae/3/128'));
		expect(out).not.toContain(encodeURIComponent('/3/1024'));
	});
});

// The Friend Log wrote its times as ISO text in UTC, which is hard to read.
describe('upstream #1103 table dates are local and short', () => {
	test('a UTC time is shown as the viewer’s own date, not as ISO text', () => {
		vi.stubEnv('TZ', 'Pacific/Auckland');
		try {
			const out = html(DateCell, { value: '2026-01-02T23:04:05Z' }).replace(/<!--.*?-->|<[^>]+>/gs, '');
			expect(out).not.toContain('2026-01-02T');
			expect(out).toMatch(/0?3/);
			expect(out).toContain('12:04');
		} finally {
			vi.unstubAllEnvs();
		}
	});
});

/** Whether the switch named `label`, or else the first choice under the heading `label`, is greyed out. */
function disabled(body: string, label: string) {
	const page = body.replace(/<!--.*?-->/gs, '');
	const named = [...page.matchAll(/<button[^>]*>/g)].map(([tag]) => tag).find((tag) => tag.includes(`aria-label="${label}"`));
	const control = named ?? /<button[^>]*data-slot="select-trigger"[^>]*>/.exec(page.slice(page.indexOf(`>${label}<`)))?.[0];
	expect(page.includes(label) && control, label).toBeTruthy();
	return /\sdisabled(?:=""|[\s>])/.test(control!);
}

// With the SteamVR overlay off, the desktop notification setting could not be changed.
describe('upstream #152 desktop notifications do not depend on the SteamVR overlay', () => {
	test('their choices are offered with the overlay off', () => {
		accountSettings.settings = { openVr: false } as never;
		try {
			expect(disabled(html(NotificationsTab, {}), m.view_settings_notifications_notifications_desktop_notifications_header())).toBe(false);
		} finally {
			accountSettings.settings = null;
		}
	});
});

// Switching the overlay's notifications off greyed out the SteamVR Overlay switch itself, with no
// way back.
describe('upstream #181 switching overlay notifications off leaves the SteamVR overlay switch', () => {
	test('the overlay can still be switched off and on', () => {
		const before = notySettings.settings.overlayNotifications;
		notySettings.settings.overlayNotifications = false;
		try {
			for (const openVr of [true, false]) {
				accountSettings.settings = { openVr } as never;
				const body = html(VrTab, {});
				expect(disabled(body, m.view_settings_notifications_notifications_steamvr_notifications_steamvr_overlay())).toBe(false);
				// What hangs off the overlay is greyed with it off, so the reading above is not a blind one.
				expect(disabled(body, m.view_settings_notifications_notifications_steamvr_notifications_overlay_notifications())).toBe(!openVr);
			}
		} finally {
			notySettings.settings.overlayNotifications = before;
			accountSettings.settings = null;
		}
	});
});

// The instances listed under a group swapped places from one read to the next.
describe('upstream #1419 a group’s instances keep their order', () => {
	const room = (id: string, name: string) => ({ location: `wrld_${id}:1~group(grp_a)`, world: { name }, memberCount: 3 });
	const order = (rooms: unknown[]) => {
		const body = html(GroupInfoTab as unknown as Component<Record<string, unknown>>, {
			group: { id: 'grp_a', name: 'G' }, groupId: 'grp_a', rooms, friends: [], posts: [], calendar: [], canManagePosts: false, canManageCalendar: false, onfollow: () => {}, onedit: () => {}, ondelete: () => {}
		});
		return [...body.matchAll(/Room (?:One|Two)/g)].map(([name]) => name).filter((name, i, all) => all.indexOf(name) === i);
	};

	test('the same instances listed in another order are drawn in the same order', () => {
		const [one, two] = [room('one', 'Room One'), room('two', 'Room Two')];
		expect(order([one, two])).toHaveLength(2);
		expect(order([two, one])).toEqual(order([one, two]));
	});
});

test('upstream #1312 OVR Toolkit has one wrist switch and one HUD switch across the settings tabs', () => {
	const body = html(VrTab, {}) + html(NotificationsTab, {});
	for (const label of [
		m.view_settings_notifications_notifications_steamvr_notifications_ovrtoolkit_wrist_notifications(),
		m.view_settings_notifications_notifications_steamvr_notifications_ovrtoolkit_hud_notifications()
	]) expect(body.split(`aria-label="${label}"`)).toHaveLength(2);
});

test('upstream #1139 #1140 the verified badge labels only explicit adult verification as 18+', async () => {
	const model = await import('../people/user-details.svelte.js');
	const { default: Profile } = await import('../components/details/user-details.svelte');
	const details = new model.UserDetails(() => 'usr_me');
	const constructor = vi.spyOn(model, 'UserDetails').mockImplementation(function () { return details; });
	try {
		for (const status of ['verified', '18+']) {
			details.user = {
				id: 'usr_a', displayName: 'Alice', state: 'offline', status: 'offline', tags: [], bioLinks: [],
				trustLevel: '', developerType: '', ageVerified: true, ageVerificationStatus: status,
				allowAvatarCopying: false, isStub: false, firstSeenAt: '', updatedAt: ''
			};
			const body = html(Profile, { userId: 'usr_a' });
			expect(body).toContain(m.dialog_user_tags_age_verified());
			// VRChat's badge turned from red to blue.
			expect(body).toContain(`text-[#3b82f6]" title="${m.dialog_user_tags_age_verified()}"`);
			expect(body.includes('18+')).toBe(status === '18+');
		}
	} finally {
		constructor.mockRestore();
	}
});
