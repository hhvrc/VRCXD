import { describe, expect, test } from 'vitest';
import { readFileSync } from 'node:fs';

import { vrchatUrl } from '../api/links.js';
import { languageClass, languagesOf } from '../people/user-display.js';

// Upstream issues whose behaviour lives in a client module or a component's source. A title
// starting "upstream #n" is what upstream/coverage.py counts.

const source = (path: string) => readFileSync(new URL(path, import.meta.url), 'utf8');

// Sign language tags were missing from profiles even when spoken languages appeared.
test('upstream #234 sign languages have a profile entry and a flag', () => {
	const codes = ['ase', 'bfi', 'dse', 'fsl', 'jsl', 'kvk'];
	const languages = languagesOf(codes.map((code) => 'language_' + code));
	expect(languages.map((l) => l.key)).toEqual(codes);
	expect(languages.map((l) => languageClass(l.key))).toEqual(['us', 'gb', 'nl', 'fr', 'jp', 'kr']);
});

// Japanese Sign Language was missing from a profile that had it.
describe('upstream #680 Japanese Sign Language is shown on a profile', () => {
	test('the language_jsl tag is a language with the Japanese flag', () => {
		const [language] = languagesOf(['language_eng', 'language_jsl']).slice(1);
		expect(language.key).toBe('jsl');
		expect(languageClass('jsl')).toBe('jp');
	});
});

// Users asked for a flag for Toki Pona.
describe('upstream #761 Toki Pona has a flag of its own', () => {
	test('language_tok is shown with the tok flag, not the unknown one', () => {
		expect(languagesOf(['language_tok'])[0].key).toBe('tok');
		expect(languageClass('tok')).toBe('tok');
		expect(languageClass('xxx')).toBe('unknown');
	});
});

// The user dialog's menu had no way to copy the user's link.
describe('upstream #685 the user dialog can copy the link to the user', () => {
	test('the menu item copies the website address of that user', () => {
		expect(vrchatUrl('user', 'usr_abc')).toBe('https://vrchat.com/home/user/usr_abc');
		expect(source('../components/details/user-details.svelte')).toMatch(/actions\.copy\(vrchatUrl\('user', userId\), m\.message_user_url_copied\(\)\)[^]*?m\.dialog_user_info_copy_url\(\)/);
	});
});

// The repository link in the settings opened a page that did not exist.
describe('upstream #564 the repository link in the settings opens the repository', () => {
	test('every link to the project points at vrcx-team/VRCX', () => {
		const tab = source('../components/settings/system-tab.svelte');
		expect(tab).toContain("url: 'https://github.com/vrcx-team/VRCX'");
		expect(tab).not.toMatch(/github\.com\/p?vrcx-team\/[^V]/);
		expect(tab).not.toContain('pvrcx-team');
	});
});

// Users asked for the badges on a profile.
describe('upstream #1003 a profile shows its badges', () => {
	const badge = (badgeId: string, extra = {}) => ({ badgeId, badgeName: `Name ${badgeId}`, badgeDescription: '', badgeImageUrl: '', showcased: true, ...extra });

	test('the public profile lists them in VRChat order, hidden ones too, and a hidden one is named so', async () => {
		const { profileBadges, badgeTitle } = await import('../people/user-badges.js');
		const shown = profileBadges([badge('b2'), badge('b1', { hidden: true })] as never, [badge('old')] as never);
		expect(shown.map((b) => b.badgeId)).toEqual(['b2', 'b1']);
		expect(badgeTitle(shown[0])).toBe('Name b2');
		expect(badgeTitle(shown[1])).toBe('Name b1 (Hidden)');
	});

	test('until the profile has loaded the stored copy is shown, and a user without any shows none', async () => {
		const { profileBadges } = await import('../people/user-badges.js');
		expect(profileBadges(undefined, [badge('old')] as never).map((b) => b.badgeId)).toEqual(['old']);
		expect(profileBadges(undefined, undefined)).toEqual([]);
	});

	test('the user dialog draws them greyed when hidden and lets only the owner change them', () => {
		const component = source('../components/details/user-details.svelte');
		expect(component).toMatch(/profileBadges\(userDialog\.profileOf\(userId\)\?\.badges, user\?\.badges\)/);
		expect(component).toMatch(/badge\.hidden && 'grayscale'/);
		expect(component).toMatch(/\{#if isSelf\}[^]*?dialog_user_badges_hidden[^]*?dialog_user_badges_showcased/);
	});
});

// Right-clicking a user or a world had no menu.
describe('upstream #716 right-click opens the context menu of users and worlds', () => {
	test('your own row in the friends sidebar and a world location each have a context menu', () => {
		const friends = source('../components/sidebar/friends-panel.svelte');
		expect(friends).toMatch(/<ContextMenu\.Trigger>[^]*?<ContextMenu\.Content>[^]*?dialog_user_actions_edit_status/);
		const location = source('../components/instance/location-menu.svelte');
		expect(location).toMatch(/<ContextMenu\.Root>[^]*?createAndSelfInvite/);
	});
});
