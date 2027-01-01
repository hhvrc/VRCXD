import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: true }));
const get = vi.hoisted(() => vi.fn());
const post = vi.hoisted(() => vi.fn());
vi.mock('../api/client.js', async (original) => ({ ...(await original<typeof import('../api/client.js')>()), api: { get, post } }));
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast }));

import { disabledContent } from '../components/instance/instance-info.svelte';
import { legacyInstanceName } from '../instances/instance-create.js';
import { parseLocation } from '../instances/location.js';
import { launchUrl, vrchatLaunchUrl, buildLegacyInstanceTag, canInvite, canInviteSelf, closedInstances, copyNewInstanceUrl, gameLaunchLink, instanceActionBar, isOpeningInstance, launchGame, loadLaunchProfile, MAX_LAUNCH_PROFILE, openInGame, parseLaunchProfile, saveLaunchProfile } from '../instances/instance-launch.svelte.js';
import { desktop } from '../agent/desktop.svelte.js';
import { vrchatAuth } from '../api/vrchat-auth.svelte.js';

beforeEach(() => {
	get.mockReset();
	post.mockReset();
	closedInstances.clear();
});

describe('the VRChat profile of the launch options', () => {
	const stored = new Map<string, string>();
	const options = { desktopMode: false, allowSecondInstance: false };

	beforeEach(() => {
		stored.clear();
		vi.stubGlobal('localStorage', { getItem: (key: string) => stored.get(key) ?? null, setItem: (key: string, value: string) => void stored.set(key, value) });
		vrchatAuth.ownerUserId = 'usr_main';
	});
	afterEach(() => {
		vrchatAuth.ownerUserId = '';
		vi.unstubAllGlobals();
	});

	test('upstream #1986 only a whole number from 0 is a profile, and an emptied field is none', () => {
		expect(['0', ' 3 ', String(MAX_LAUNCH_PROFILE)].map(parseLaunchProfile)).toEqual([0, 3, MAX_LAUNCH_PROFILE]);
		expect(['', '  '].map(parseLaunchProfile)).toEqual([null, null]);
		for (const text of ['-1', '1.5', '1e3', '1 --no-vr', 'one', String(MAX_LAUNCH_PROFILE + 1)]) expect(parseLaunchProfile(text), text).toBeUndefined();
	});

	test('upstream #1968 a launch carries the profile chosen for its own account', async () => {
		saveLaunchProfile('usr_main', 0);
		saveLaunchProfile('usr_alt', 2);
		const sent = async (account: string) => {
			vrchatAuth.ownerUserId = account;
			await launchGame('wrld_1:2~friends(usr_abc)', 'abc', options);
			return post.mock.lastCall;
		};
		const url = 'vrchat://launch?ref=vrcx.app&id=wrld_1:2~friends(usr_abc)&shortName=abc';
		expect(await sent('usr_main')).toEqual(['/1/accounts/usr_main/game/launch', { url, ...options, profile: 0 }]);
		expect(await sent('usr_alt')).toEqual(['/1/accounts/usr_alt/game/launch', { url, ...options, profile: 2 }]);
		// None chosen, or emptied again: the PC's own launch arguments decide.
		expect((await sent('usr_other'))?.[1]).toEqual({ url, ...options, profile: null });
		saveLaunchProfile('usr_alt', null);
		expect((await sent('usr_alt'))?.[1]).toEqual({ url, ...options, profile: null });
	});

	test('a stored value that is no profile counts as none', () => {
		for (const value of ['"1"', '-1', '1.5', '{', 'null']) {
			stored.set('vrcx.launchProfile.usr_main', value);
			expect(loadLaunchProfile('usr_main'), value).toBeNull();
		}
	});
});

test('upstream #369 custom IDs keep hyphens without admitting extra location tags', () => {
	const instanceName = legacyInstanceName('Club-42-west');
	const tag = buildLegacyInstanceTag({ instanceName, userId: 'usr_me', accessType: 'public', region: 'Europe' });
	expect(tag).toBe('Club-42-west~region(eu)');
	expect(parseLocation('wrld_test:' + tag).instanceName).toBe('Club-42-west');
	expect(legacyInstanceName('one-two~private(usr_me):3')).toBe('one-twoprivateusrme3');
	expect(legacyInstanceName('~: /')).toBe('');
});

test('upstream #1006 custom instances keep the world and group in website and game links', () => {
	const tag = buildLegacyInstanceTag({ instanceName: 'Club42', userId: 'usr_me', accessType: 'group', groupId: 'grp_club', groupAccessType: 'plus', region: 'Europe' });
	expect(tag).toBe('Club42~group(grp_club)~groupAccessType(plus)~region(eu)');
	for (const world of ['wrld_first', 'wrld_second']) {
		const location = `${world}:${tag}`;
		const web = new URL(launchUrl(parseLocation(location)));
		expect(web.searchParams.get('worldId')).toBe(world);
		expect(web.searchParams.get('instanceId')).toBe(tag);
		expect(new URL(vrchatLaunchUrl(location)).searchParams.get('id')).toBe(location);
	}
});

describe('buildLegacyInstanceTag', () => {
	const base = { instanceName: '12345', userId: 'usr_test', accessType: 'public', region: 'US West' };

	test('upstream #229 public instances carry only the region', () => {
		expect(buildLegacyInstanceTag(base)).toBe('12345~region(us)');
		expect(buildLegacyInstanceTag({ ...base, region: 'US East' })).toBe('12345~region(use)');
		expect(buildLegacyInstanceTag({ ...base, region: 'Europe' })).toBe('12345~region(eu)');
		expect(buildLegacyInstanceTag({ ...base, region: 'Japan' })).toBe('12345~region(jp)');
	});

	test('friends+ is hidden and friends is friends', () => {
		expect(buildLegacyInstanceTag({ ...base, accessType: 'friends+' })).toBe('12345~hidden(usr_test)~region(us)');
		expect(buildLegacyInstanceTag({ ...base, accessType: 'friends' })).toBe('12345~friends(usr_test)~region(us)');
	});

	test('invite is private, and invite+ adds canRequestInvite', () => {
		expect(buildLegacyInstanceTag({ ...base, accessType: 'invite+' })).toBe('12345~private(usr_test)~canRequestInvite~region(us)');
		expect(buildLegacyInstanceTag({ ...base, accessType: 'invite' })).toBe('12345~private(usr_test)~region(us)');
	});

	test('group instances carry the group and its access type, and ageGate only there', () => {
		expect(buildLegacyInstanceTag({ ...base, accessType: 'group', groupId: 'grp_abc', groupAccessType: 'plus' })).toBe('12345~group(grp_abc)~groupAccessType(plus)~region(us)');
		expect(buildLegacyInstanceTag({ ...base, accessType: 'group', groupId: 'grp_abc', groupAccessType: 'members', ageGate: true })).toBe('12345~group(grp_abc)~groupAccessType(members)~ageGate~region(us)');
		expect(buildLegacyInstanceTag({ ...base, ageGate: true })).toBe('12345~region(us)');
	});

	test('strict is added for invite and friends only', () => {
		expect(buildLegacyInstanceTag({ ...base, accessType: 'invite', strict: true })).toBe('12345~private(usr_test)~region(us)~strict');
		expect(buildLegacyInstanceTag({ ...base, accessType: 'friends', strict: true })).toBe('12345~friends(usr_test)~region(us)~strict');
		expect(buildLegacyInstanceTag({ ...base, strict: true })).toBe('12345~region(us)');
		expect(buildLegacyInstanceTag({ ...base, accessType: 'friends+', strict: true })).toBe('12345~hidden(usr_test)~region(us)');
	});

	test('an empty name or an unknown region adds nothing', () => {
		expect(buildLegacyInstanceTag({ ...base, instanceName: '' })).toBe('~region(us)');
		expect(buildLegacyInstanceTag({ ...base, region: 'Mars' })).toBe('12345');
	});
});

describe('canInvite', () => {
	const me = 'usr_me';
	const here = 'wrld_last:12345';

	test('nothing to invite to without a location', () => {
		expect(canInvite('', me, here)).toBe(false);
		expect(canInvite(null as unknown as string, me, here)).toBe(false);
	});

	test('public, group and own instances can be invited to', () => {
		expect(canInvite('wrld_123:instance', me, here)).toBe(true);
		expect(canInvite('wrld_123:instance~group(grp_123)~groupAccessType(public)', me, here)).toBe(true);
		expect(canInvite('wrld_123:instance~private(usr_me)', me, here)).toBe(true);
	});

	test('invite or friends instances of someone else cannot', () => {
		expect(canInvite('wrld_123:instance~private(usr_other)', me, here)).toBe(false);
		expect(canInvite('wrld_123:instance~friends(usr_other)', me, here)).toBe(false);
	});

	// The Invite button stayed grey in another user's friends+ or invite+ instance while in it.
	test('upstream #1547 a friends+ or invite+ instance of someone else only when you are in it', () => {
		for (const location of ['wrld_123:instance~hidden(usr_other)', 'wrld_123:instance~private(usr_other)~canRequestInvite']) {
			expect(canInvite(location, me, location)).toBe(true);
			expect(canInvite(location, me, here)).toBe(false);
		}
	});

	test('a closed instance cannot', () => {
		closedInstances.set('wrld_123:instance', '2024-01-01');
		expect(canInvite('wrld_123:instance', me, here)).toBe(false);
	});
});

describe('canInviteSelf', () => {
	const me = 'usr_me';

	test('nothing to join without a location', () => {
		expect(canInviteSelf('', me, new Set())).toBe(false);
		expect(canInviteSelf(null as unknown as string, me, new Set())).toBe(false);
	});

	test('your own and public instances', () => {
		expect(canInviteSelf('wrld_123:instance~private(usr_me)', me, new Set())).toBe(true);
		expect(canInviteSelf('wrld_123:instance', me, new Set())).toBe(true);
	});

	test('a friends instance only when its owner is a friend', () => {
		expect(canInviteSelf('wrld_123:instance~friends(usr_owner)', me, new Set(['usr_owner']))).toBe(true);
		expect(canInviteSelf('wrld_123:instance~friends(usr_other)', me, new Set())).toBe(false);
	});

	test('a closed instance cannot be joined', () => {
		closedInstances.set('wrld_123:instance', '2024-01-01');
		expect(canInviteSelf('wrld_123:instance', me, new Set())).toBe(false);
	});

	test('an open invite instance of someone else can', () => {
		expect(canInviteSelf('wrld_123:instance~private(usr_other)', me, new Set())).toBe(true);
	});
});

// The original's InstanceActionBar: `v-if="canInviteSelf"` wraps Launch and the button beside it.
describe('instanceActionBar', () => {
	const me = 'usr_me';

	afterEach(() => {
		vi.useRealTimers();
		desktop.connected = false;
		desktop.gameRunning = false;
	});

	test('upstream #615 Launch shows with Invite Yourself where you can invite yourself', () => {
		expect(instanceActionBar('wrld_123:instance', me, new Set())).toEqual({ visible: true, opensInGame: false, opening: false });
		expect(instanceActionBar('wrld_123:instance~friends(usr_owner)', me, new Set(['usr_owner'])).visible).toBe(true);
	});

	test('neither button shows where you cannot: a friends instance of no friend, a closed instance, no location', () => {
		expect(instanceActionBar('wrld_123:instance~friends(usr_other)', me, new Set()).visible).toBe(false);
		closedInstances.set('wrld_123:closed', '2024-01-01');
		expect(instanceActionBar('wrld_123:closed', me, new Set()).visible).toBe(false);
		expect(instanceActionBar('offline', me, new Set()).visible).toBe(false);
	});

	test('the second button opens in the game when it runs next to a connected desktop app', () => {
		desktop.connected = true;
		expect(instanceActionBar('wrld_123:instance', me).opensInGame).toBe(false);
		desktop.gameRunning = true;
		expect(instanceActionBar('wrld_123:instance', me).opensInGame).toBe(true);
	});

	test('it spins while an instance opens and for a second after, as isOpeningInstance', async () => {
		vi.useFakeTimers();
		desktop.connected = true;
		desktop.gameRunning = true;
		get.mockResolvedValue({});
		expect(instanceActionBar('wrld_123:instance', me).opening).toBe(false);

		const opened = openInGame('wrld_123:instance');
		expect(instanceActionBar('wrld_123:instance', me).opening).toBe(true);
		expect(await openInGame('wrld_123:instance')).toBe('ignored');
		expect(await opened).toBe('opened');
		expect(instanceActionBar('wrld_123:instance', me).opening).toBe(true);

		vi.advanceTimersByTime(1000);
		expect(isOpeningInstance()).toBe(false);
		expect(instanceActionBar('wrld_123:instance', me).opening).toBe(false);
	});

	test('a self invite, with no game to open it in, never spins', async () => {
		vi.useFakeTimers();
		get.mockResolvedValue({});
		const opened = openInGame('wrld_123:instance');
		expect(instanceActionBar('wrld_123:instance', me).opening).toBe(false);
		await opened;
		vi.advanceTimersByTime(1000);
	});
});

describe('gameLaunchLink', () => {
	const friends = 'wrld_123:456~friends(usr_abc)';

	test('a given short name is used for a non-public instance without asking', async () => {
		expect(await gameLaunchLink(friends, 'myShort')).toBe('vrchat://launch?ref=vrcx.app&id=wrld_123:456~friends(usr_abc)&shortName=myShort');
		expect(get).not.toHaveBeenCalled();
	});

	test('otherwise the short name is fetched', async () => {
		get.mockResolvedValue({ shortName: 'fetched123' });
		expect(await gameLaunchLink(friends, '')).toContain('shortName=fetched123');
		expect(get).toHaveBeenCalled();
	});

	test('the secure name stands in for an empty short name', async () => {
		get.mockResolvedValue({ shortName: '', secureName: 'secure456' });
		expect(await gameLaunchLink(friends, '')).toContain('shortName=secure456');
	});

	test('no short name when VRChat has none', async () => {
		get.mockResolvedValue({});
		expect(await gameLaunchLink(friends, '')).toBe('vrchat://launch?ref=vrcx.app&id=wrld_123:456~friends(usr_abc)');
		get.mockRejectedValue(new Error('not found'));
		expect(await gameLaunchLink(friends, '')).toBe('vrchat://launch?ref=vrcx.app&id=wrld_123:456~friends(usr_abc)');
	});

	test('public instances are asked about too', async () => {
		get.mockResolvedValue({});
		await gameLaunchLink('wrld_123:456', '');
		expect(get).toHaveBeenCalled();
	});
});

// The New Instance dialog's Copy (d07ff288 sent it through copyText): the original's copyInstanceUrl
// looks the short name up again and copies the https launch url, with one toast either way.
describe('copyNewInstanceUrl', () => {
	const location = 'wrld_123:456~friends(usr_abc)';
	const written: string[] = [];

	beforeEach(() => {
		written.length = 0;
		toast.success.mockReset();
		toast.error.mockReset();
		vi.stubGlobal('navigator', { clipboard: { writeText: async (text: string) => void written.push(text) } });
	});
	afterEach(() => vi.unstubAllGlobals());

	test('copies the launch url with the fetched short name and says so once', async () => {
		get.mockResolvedValue({ shortName: 'short1' });

		expect(await copyNewInstanceUrl(location)).toEqual({ shortName: 'short1', copied: true });

		expect(get).toHaveBeenCalledWith(expect.stringContaining('/instances/short-name'), { location });
		expect(written).toEqual([`https://vrchat.com/home/launch?worldId=wrld_123&instanceId=${encodeURIComponent('456~friends(usr_abc)')}&shortName=short1`]);
		expect(toast.success.mock.calls).toEqual([['Copied successfully!']]);
		expect(toast.error).not.toHaveBeenCalled();
	});

	test('a short name that cannot be looked up leaves it out of the url', async () => {
		get.mockRejectedValue(new Error('not found'));

		expect(await copyNewInstanceUrl(location)).toEqual({ shortName: '', copied: true });
		expect(written).toEqual([`https://vrchat.com/home/launch?worldId=wrld_123&instanceId=${encodeURIComponent('456~friends(usr_abc)')}`]);
	});

	test('a refused clipboard is told to the dialog and said once as "Copy failed"', async () => {
		get.mockResolvedValue({ shortName: 'short1' });
		vi.stubGlobal('navigator', { clipboard: { writeText: () => Promise.reject(new DOMException('denied', 'NotAllowedError')) } });

		expect(await copyNewInstanceUrl(location)).toEqual({ shortName: 'short1', copied: false });
		expect(toast.success).not.toHaveBeenCalled();
		expect(toast.error.mock.calls).toEqual([['Copy failed']]);
	});
});

// The original's LaunchOptionsDialog asks GetVRChatLaunchArguments when it opens and shows the row
// only when there is something; here the agent told the server, and the desktop status carries it.
describe('disabledContent', () => {
	test('nothing for missing or empty settings', () => {
		expect(disabledContent(undefined)).toEqual([]);
		expect(disabledContent({})).toEqual([]);
	});

	test('the settings turned off, in the original order', () => {
		expect(disabledContent({ stickers: false, emoji: false, props: true })).toEqual(['emoji', 'stickers']);
	});

	test('settings the instance does not mention are not disabled', () => {
		expect(disabledContent({ emoji: true })).toEqual([]);
	});
});
