import { describe, expect, test } from 'vitest';
import { readFileSync } from 'node:fs';

import { vrchatUrl } from '../api/links.js';
import { languageClass, languagesOf } from '../people/user-display.js';

// Upstream issues whose behaviour lives in a client module or a component's source. A title
// starting "upstream #n" is what upstream/coverage.py counts.

const source = (path: string) => readFileSync(new URL(path, import.meta.url), 'utf8');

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
