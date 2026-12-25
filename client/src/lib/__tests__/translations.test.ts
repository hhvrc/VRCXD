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

// Each PR checks a specific message it touched, including when English changes or a
// locale disappears. Compare to bundled upstream so later corrections remain valid.
function checkMessage(locale: string, key: string) {
	expect(locales).toContain(locale);
	const expected = original(locale)[key];
	expect(expected).toBeTruthy();
	expect(port(locale)[key]).toBe(expected);
}

test('upstream #1206 zh-TW nav_tooltip_charts', () => checkMessage('zh-TW', 'nav_tooltip_charts'));
test('upstream #1220 zh-CN dialog_world_info_platform', () => checkMessage('zh-CN', 'dialog_world_info_platform'));
test('upstream #1279 ja table_playerList_note', () => checkMessage('ja', 'table_playerList_note'));
test('upstream #1293 zh-CN table_playerList_note', () => checkMessage('zh-CN', 'table_playerList_note'));
test('upstream #1294 th language', () => checkMessage('th', 'language'));
test('upstream #1303 zh-CN dialog_avatar_info_memo', () => checkMessage('zh-CN', 'dialog_avatar_info_memo'));
test('upstream #1346 zh-TW view_notification_filters_event_announcement', () => checkMessage('zh-TW', 'view_notification_filters_event_announcement'));
test('upstream #1356 zh-CN nav_tooltip_tools', () => checkMessage('zh-CN', 'nav_tooltip_tools'));
test('upstream #1364 ja nav_tooltip_tools', () => checkMessage('ja', 'nav_tooltip_tools'));
test('upstream #1375 ja view_tools_header', () => checkMessage('ja', 'view_tools_header'));
test('upstream #1376 zh-TW table_friendList_no', () => checkMessage('zh-TW', 'table_friendList_no'));
test('upstream #1377 zh-CN view_tools_header', () => checkMessage('zh-CN', 'view_tools_header'));
test('upstream #1380 zh-CN table_friendList_no', () => checkMessage('zh-CN', 'table_friendList_no'));
test('upstream #1403 ru nav_tooltip_tools', () => checkMessage('ru', 'nav_tooltip_tools'));
test('upstream #1407 ja dialog_gallery_icons_item', () => checkMessage('ja', 'dialog_gallery_icons_item'));
test('upstream #1437 zh-CN prompt_redeem_cancel', () => checkMessage('zh-CN', 'prompt_redeem_cancel'));
test('upstream #1467 zh-TW table_feed_user', () => checkMessage('zh-TW', 'table_feed_user'));
test('upstream #1470 ja view_settings_general_vrcx_updater_updater_disabled', () => checkMessage('ja', 'view_settings_general_vrcx_updater_updater_disabled'));
test('upstream #1483 zh-CN nav_menu_github', () => checkMessage('zh-CN', 'nav_menu_github'));
test('upstream #1486 zh-TW nav_menu_github', () => checkMessage('zh-TW', 'nav_menu_github'));
test('upstream #1513 zh-TW view_tools_other_header', () => checkMessage('zh-TW', 'view_tools_other_header'));
test('upstream #1514 zh-CN view_tools_other_header', () => checkMessage('zh-CN', 'view_tools_other_header'));
test('upstream #1539 pl confirm_title', () => checkMessage('pl', 'confirm_title'));
test('upstream #1555 ja status_title', () => checkMessage('ja', 'status_title'));
test('upstream #1561 zh-CN status_title', () => checkMessage('zh-CN', 'status_title'));
test('upstream #1571 zh-TW status_title', () => checkMessage('zh-TW', 'status_title'));
test('upstream #1577 zh-CN confirm_title', () => checkMessage('zh-CN', 'confirm_title'));
test('upstream #1587 ja confirm_invite', () => checkMessage('ja', 'confirm_invite'));
test('upstream #1603 ja location_offline', () => checkMessage('ja', 'location_offline'));
test('upstream #1628 zh-CN confirm_unfriend', () => checkMessage('zh-CN', 'confirm_unfriend'));
test('upstream #1638 ja dialog_user_info_show_mutual_friends', () => checkMessage('ja', 'dialog_user_info_show_mutual_friends'));
test('upstream #1642 ja side_panel_pending_offline', () => checkMessage('ja', 'side_panel_pending_offline'));
test('upstream #1650 zh-TW common_no_data', () => checkMessage('zh-TW', 'common_no_data'));
test('upstream #1665 zh-TW message_error', () => checkMessage('zh-TW', 'message_error'));
test('upstream #1668 fr nav_tooltip_tools', () => checkMessage('fr', 'nav_tooltip_tools'));
test('upstream #1673 zh-CN message_error', () => checkMessage('zh-CN', 'message_error'));
test('upstream #1693 zh-TW common_feature_relocated_title', () => checkMessage('zh-TW', 'common_feature_relocated_title'));
test('upstream #1699 hu side_panel_me', () => checkMessage('hu', 'side_panel_me'));
test('upstream #1701 pt language', () => checkMessage('pt', 'language'));
test('upstream #1716 zh-TW common_sort_by', () => checkMessage('zh-TW', 'common_sort_by'));
test('upstream #1750 hu status_title', () => checkMessage('hu', 'status_title'));
test('upstream #1753 ja common_no_more', () => checkMessage('ja', 'common_no_more'));
test('upstream #1755 ja translator', () => checkMessage('ja', 'translator'));
test('upstream #1757 ja common_duration', () => checkMessage('ja', 'common_duration'));
test('upstream #1809 zh-CN dialog_user_info_instance_closed_at', () => checkMessage('zh-CN', 'dialog_user_info_instance_closed_at'));
test('upstream #1818 zh-TW common_no_more', () => checkMessage('zh-TW', 'common_no_more'));
test('upstream #1823 th status_title', () => checkMessage('th', 'status_title'));
test('upstream #1834 ja common_time_units_day', () => checkMessage('ja', 'common_time_units_day'));
test('upstream #1836 zh-CN common_time_units_day', () => checkMessage('zh-CN', 'common_time_units_day'));
test('upstream #1855 zh-CN confirm_enable_action', () => checkMessage('zh-CN', 'confirm_enable_action'));
test('upstream #1876 zh-CN dialog_group_edit_icon', () => checkMessage('zh-CN', 'dialog_group_edit_icon'));
test('upstream #1914 ja view_settings_advanced_advanced_youtube_api_enable_tooltip', () => checkMessage('ja', 'view_settings_advanced_advanced_youtube_api_enable_tooltip'));
test('upstream #1916 ja common_time_units_min', () => checkMessage('ja', 'common_time_units_min'));
test('upstream #1937 ru nav_tooltip_friends_locations', () => checkMessage('ru', 'nav_tooltip_friends_locations'));
test('upstream #1957 zh-CN view_login_qr_hint', () => checkMessage('zh-CN', 'view_login_qr_hint'));

describe('the original translations', () => {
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
	test('the favorites export pickers, the avatar performance levels and the avatar-changed toast are messages', () => {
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
