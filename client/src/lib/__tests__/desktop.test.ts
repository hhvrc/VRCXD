import { describe, expect, test } from 'vitest';
import { desktopFrom } from '../agent/desktop.svelte.js';
import { vrchatLaunchUrl } from '../instances/instance-launch.svelte.js';

describe("the account's PC as the page keeps it", () => {
	test('takes what the server sent', () => {
		const state = desktopFrom({ connected: true, gameRunning: true, clientName: 'PC', steamVrRunning: true, capabilities: ['launch', 'ipc'], folders: { appData: 'a', photos: 'p', screenshots: 's', cache: 'c', ugcPhotos: 'u', crashDumps: 'd' } });

		expect(state).toMatchObject({ connected: true, gameRunning: true, clientName: 'PC', steamVrRunning: true, capabilities: ['launch', 'ipc'], folders: { appData: 'a' } });
	});

	test('reads what an older server leaves out or sends as null as the default', () => {
		expect(desktopFrom({ connected: false, gameRunning: false, clientName: null, lastLaunchArguments: null, os: null })).toEqual({
			connected: false,
			gameRunning: false,
			clientId: null,
			clientName: '',
			gameStartedAt: null,
			lastGameStartedAt: null,
			lastGameStoppedAt: null,
			gameNoVr: false,
			steamVrRunning: false,
			hmdAfk: false,
			lastLaunchArguments: '',
			capabilities: [],
			os: null,
			folders: null
		});
	});
});

describe('the vrchat://launch link', () => {
	test("is the original's getLaunchUrl, with the short name when there is one", () => {
		expect(vrchatLaunchUrl('wrld_1:2~private(usr_a)', 'abc')).toBe('vrchat://launch?ref=vrcx.app&id=wrld_1:2~private(usr_a)&shortName=abc');
		expect(vrchatLaunchUrl('wrld_1:2', null)).toBe('vrchat://launch?ref=vrcx.app&id=wrld_1:2');
	});
});
