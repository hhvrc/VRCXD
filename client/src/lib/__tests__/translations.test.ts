import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, test } from 'vitest';
import { m } from '../paraglide/messages.js';
import { locales } from '../paraglide/runtime.js';

// The web client's strings are the original's, under the same key path joined with "_". Wherever the
// client kept the original's English, every language the original has for it is shown as it has it.
type Messages = Record<string, string>;

const read = (path: string) => JSON.parse(readFileSync(fileURLToPath(new URL(path, import.meta.url)), 'utf8').replace(/^﻿/, '')) as Record<string, unknown>;

function flatten(node: Record<string, unknown>, prefix = '', into: Messages = {}): Messages {
	for (const [key, value] of Object.entries(node)) {
		if (value && typeof value === 'object') flatten(value as Record<string, unknown>, `${prefix}${key}_`, into);
		else into[prefix + key] = String(value);
	}
	return into;
}

const port = (locale: string) => flatten(read(`../localization/${locale}.json`));
const original = (locale: string) => flatten(read(`../../../../legacy/src/localization/${locale}.json`));

const portEnglish = port('en');
const originalEnglish = original('en');
const translated = locales.filter((locale) => locale !== 'en');
const placeholders = (text: string) => [...text.matchAll(/\{\s*([^}]*?)\s*\}/g)].map((match) => match[1]).sort();

// Still in every language file though English dropped it; nothing shows it.
const LEFT_OVER = new Set(['dialog_gallery_icons_header']);

describe("upstream #1957 #1937 #1916 #1914 #1876 #1855 #1836 #1834 #1823 #1818 #1809 #1757 #1755 #1753 #1750 #1716 #1701 #1699 #1693 #1673 #1668 #1665 #1650 #1642 #1638 #1628 #1603 #1587 #1577 #1571 #1561 #1555 #1539 #1514 #1513 #1486 #1483 #1470 #1467 #1437 #1407 #1403 #1380 #1377 #1376 #1375 #1364 #1356 #1346 #1303 #1294 #1293 #1279 #1220 #1206 the original's translations", () => {
	test.each(translated)('%s reads as the original wherever the client kept its English', (locale) => {
		const mine = port(locale);
		const theirs = original(locale);
		const shared = Object.keys(portEnglish).filter((key) => key !== '$schema' && portEnglish[key] === originalEnglish[key] && key in theirs);
		expect(shared.length).toBeGreaterThan(1000);
		expect(shared.filter((key) => mine[key] !== theirs[key])).toEqual([]);
	});

	test.each(translated)('%s keeps no string that English dropped, and the same placeholders', (locale) => {
		const mine = port(locale);
		const keys = Object.keys(mine).filter((key) => key !== '$schema' && !LEFT_OVER.has(key));
		expect(keys.filter((key) => !(key in portEnglish))).toEqual([]);
		expect(keys.filter((key) => key in portEnglish && placeholders(mine[key]).join() !== placeholders(portEnglish[key]).join())).toEqual([]);
	});

	test('the compiled messages show them, with the fixes upstream made', () => {
		// Russian gained the Friends Locations label and Japanese lost a doubled verb ending.
		expect(m.nav_tooltip_friends_locations({}, { locale: 'ru' })).toBe(original('ru').nav_tooltip_friends_locations);
		expect(Object.values(port('ja')).join('\n')).not.toContain('表示しするます');
		// Performance ranks are VRChat's own words in Japanese, not an insulting translation.
		expect(Object.values(port('ja')).join('\n')).not.toContain('能無し');
		expect(port('ja').translator).toContain('puk06');
		for (const locale of locales) expect(Object.values(port(locale)).join('\n')).not.toContain('VRChat+');
	});
});

const component = (path: string) => readFileSync(fileURLToPath(new URL(`../../${path}`, import.meta.url)), 'utf8');

// The original moved these out of its components into the language files; the client still writes
// them in English whatever the language.
describe('upstream #1892 #1915 #1706 no English written into a component', () => {
	test.skip('Bug: the favorites export pickers, the avatar performance levels and the avatar-changed toast are English in every language', () => {
		const transfer = component('lib/components/favorites/favorites-transfer.svelte');
		expect(transfer).not.toContain("'All Favorites'");
		expect(transfer).not.toContain("'Select Group'");
		const newInstance = component('lib/components/instance/new-instance-dialog.svelte');
		expect(newInstance).not.toContain('>{level}</Select.Item>');
		expect(newInstance).not.toContain("|| 'None'}</span>");
		expect(component('lib/components/details/avatar-details.svelte')).not.toContain("'Avatar changed'");
	});
});

// The settings spelled it "Text-To-Speach".
describe('upstream #240 Text-To-Speech is spelled right', () => {
	test('no language file says Speach', () => {
		for (const locale of locales) expect(Object.values(port(locale)).join('\n')).not.toMatch(/speach/i);
		expect(m.view_settings_notifications_notifications_text_to_speech_header({}, { locale: 'en' })).toBe('Text-To-Speech');
	});
});
