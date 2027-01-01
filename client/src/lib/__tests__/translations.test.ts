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

test('upstream #458 zh-TW dialog_group_actions_unrepresent_tooltip', () => checkMessage('zh-TW', 'dialog_group_actions_unrepresent_tooltip'));
test('upstream #488 zh-CN view_friend_list_bulk_unfriend_selection', () => checkMessage('zh-CN', 'view_friend_list_bulk_unfriend_selection'));
test('upstream #497 zh-CN dialog_world_actions_new_instance', () => checkMessage('zh-CN', 'dialog_world_actions_new_instance'));
test('upstream #503 zh-CN dialog_change_log_donate', () => checkMessage('zh-CN', 'dialog_change_log_donate'));
test('upstream #504 zh-TW view_friend_list_bulk_unfriend_selection', () => checkMessage('zh-TW', 'view_friend_list_bulk_unfriend_selection'));
test('upstream #516 zh-CN view_settings_advanced_advanced_relaunch_vrchat_description', () => checkMessage('zh-CN', 'view_settings_advanced_advanced_relaunch_vrchat_description'));
test('upstream #522 ja dialog_group_actions_request_join_tooltip', () => checkMessage('ja', 'dialog_group_actions_request_join_tooltip'));
test('upstream #534 ja dialog_group_members_filters_users_with_no_role', () => checkMessage('ja', 'dialog_group_members_filters_users_with_no_role'));
test('upstream #539 ja dialog_screenshot_metadata_drag', () => checkMessage('ja', 'dialog_screenshot_metadata_drag'));
test('upstream #543 zh-TW dialog_group_members_sorting_joined_at_asc', () => checkMessage('zh-TW', 'dialog_group_members_sorting_joined_at_asc'));
test('upstream #546 zh-TW dialog_screenshot_metadata_drag', () => checkMessage('zh-TW', 'dialog_screenshot_metadata_drag'));
test('upstream #547 fr side_panel_search_result_offline', () => checkMessage('fr', 'side_panel_search_result_offline'));
test('upstream #549 ja view_settings_advanced_advanced_app_launcher_header', () => checkMessage('ja', 'view_settings_advanced_advanced_app_launcher_header'));
test('upstream #552 zh-CN dialog_group_members_filters_users_with_no_role', () => checkMessage('zh-CN', 'dialog_group_members_filters_users_with_no_role'));
test('upstream #561 zh-TW view_settings_advanced_advanced_cache_debug_udon_exception_logging', () => checkMessage('zh-TW', 'view_settings_advanced_advanced_cache_debug_udon_exception_logging'));
test('upstream #563 ja dialog_new_instance_create_instance', () => checkMessage('ja', 'dialog_new_instance_create_instance'));
test('upstream #580 zh-CN dialog_new_instance_role_placeholder', () => checkMessage('zh-CN', 'dialog_new_instance_role_placeholder'));
test('upstream #591 fr view_settings_appearance_appearance_theme_mode_material3', () => checkMessage('fr', 'view_settings_appearance_appearance_theme_mode_material3'));
test('upstream #593 ja dialog_user_info_instance_game_version', () => checkMessage('ja', 'dialog_user_info_instance_game_version'));
test('upstream #599 ja dialog_gallery_icons_emoji_animation_styles', () => checkMessage('ja', 'dialog_gallery_icons_emoji_animation_styles'));
test('upstream #607 ja dialog_group_actions_visibility_hidden', () => checkMessage('ja', 'dialog_group_actions_visibility_hidden'));
test('upstream #626 vi dialog_avatar_actions_make_public', () => checkMessage('vi', 'dialog_avatar_actions_make_public'));
test('upstream #629 zh-CN dialog_config_json_delete_old_cache', () => checkMessage('zh-CN', 'dialog_config_json_delete_old_cache'));
test('upstream #630 ja dialog_config_json_picture_sort_by_date', () => checkMessage('ja', 'dialog_config_json_picture_sort_by_date'));
test('upstream #631 vi prompt_totp_use_otp', () => checkMessage('vi', 'prompt_totp_use_otp'));
test('upstream #659 fr dialog_group_members_representing', () => checkMessage('fr', 'dialog_group_members_representing'));
test('upstream #666 ru dialog_group_posts_posts_count', () => checkMessage('ru', 'dialog_group_posts_posts_count'));
test('upstream #667 ja dialog_group_actions_visibility_hidden', () => checkMessage('ja', 'dialog_group_actions_visibility_hidden'));
test('upstream #675 zh-CN view_settings_notifications_notifications_text_to_speech_tts_voice', () => checkMessage('zh-CN', 'view_settings_notifications_notifications_text_to_speech_tts_voice'));
test('upstream #679 zh-CN dialog_user_actions_request_invite_with_message', () => checkMessage('zh-CN', 'dialog_user_actions_request_invite_with_message'));
test('upstream #692 ru dialog_group_member_moderation_choose_roles_placeholder', () => checkMessage('ru', 'dialog_group_member_moderation_choose_roles_placeholder'));
test('upstream #696 zh-CN dialog_avatar_actions_create_impostor', () => checkMessage('zh-CN', 'dialog_avatar_actions_create_impostor'));
test('upstream #700 ja view_settings_advanced_advanced_screenshot_helper_copy_to_clipboard', () => checkMessage('ja', 'view_settings_advanced_advanced_screenshot_helper_copy_to_clipboard'));
test('upstream #715 ru dialog_user_status_ask_me', () => checkMessage('ru', 'dialog_user_status_ask_me'));
test('upstream #717 zh-CN view_settings_advanced_advanced_vrc_registry_backup', () => checkMessage('zh-CN', 'view_settings_advanced_advanced_vrc_registry_backup'));
test('upstream #723 ru dialog_shared_feed_filters_reset', () => checkMessage('ru', 'dialog_shared_feed_filters_reset'));
test('upstream #734 es dialog_group_info_role_created_at', () => checkMessage('es', 'dialog_group_info_role_created_at'));
test('upstream #745 zh-CN table_notification_photo', () => checkMessage('zh-CN', 'table_notification_photo'));
test('upstream #750 ru view_settings_notifications_notifications_steamvr_notifications_ovrtoolkit_hud_notifications', () => checkMessage('ru', 'view_settings_notifications_notifications_steamvr_notifications_ovrtoolkit_hud_notifications'));
test('upstream #755 zh-CN view_settings_notifications_notifications_steamvr_notifications_ovrtoolkit_wrist_notifications', () => checkMessage('zh-CN', 'view_settings_notifications_notifications_steamvr_notifications_ovrtoolkit_wrist_notifications'));
test('upstream #766 pl dialog_group_member_moderation_add_roles', () => checkMessage('pl', 'dialog_group_member_moderation_add_roles'));
test('upstream #769 pl side_panel_active', () => checkMessage('pl', 'side_panel_active'));
test('upstream #770 ru dialog_user_info_play_time', () => checkMessage('ru', 'dialog_user_info_play_time'));
test('upstream #779 ru dialog_user_actions_edit_pronouns', () => checkMessage('ru', 'dialog_user_actions_edit_pronouns'));
test('upstream #780 zh-CN dialog_group_member_moderation_delete_blocked_requests', () => checkMessage('zh-CN', 'dialog_group_member_moderation_delete_blocked_requests'));
test('upstream #805 zh-CN dialog_set_avatar_tags_custom_tags_placeholder', () => checkMessage('zh-CN', 'dialog_set_avatar_tags_custom_tags_placeholder'));
test('upstream #813 fr dialog_group_posts_edited_at', () => checkMessage('fr', 'dialog_group_posts_edited_at'));
test('upstream #814 es dialog_user_actions_edit_pronouns', () => checkMessage('es', 'dialog_user_actions_edit_pronouns'));
test('upstream #815 ru dialog_user_info_booping', () => checkMessage('ru', 'dialog_user_info_booping'));
test('upstream #819 es view_settings_wrist_overlay_steamvr_wrist_overlay_show_cpu_usage', () => checkMessage('es', 'view_settings_wrist_overlay_steamvr_wrist_overlay_show_cpu_usage'));
test('upstream #851 es prompt_proxy_settings_restart', () => checkMessage('es', 'prompt_proxy_settings_restart'));
test('upstream #854 ja dialog_gallery_icons_emoji_animation_type', () => checkMessage('ja', 'dialog_gallery_icons_emoji_animation_type'));
test('upstream #860 ru prompt_proxy_settings_restart', () => checkMessage('ru', 'prompt_proxy_settings_restart'));
test('upstream #865 ja view_settings_appearance_side_panel_sorting_time_in_instance', () => checkMessage('ja', 'view_settings_appearance_side_panel_sorting_time_in_instance'));
test('upstream #870 zh-CN view_settings_wrist_overlay_steamvr_wrist_overlay_show_cpu_usage', () => checkMessage('zh-CN', 'view_settings_wrist_overlay_steamvr_wrist_overlay_show_cpu_usage'));
test('upstream #871 zh-CN dialog_group_actions_create_post', () => checkMessage('zh-CN', 'dialog_group_actions_create_post'));
test('upstream #887 zh-CN dialog_group_actions_unrepresent_tooltip', () => checkMessage('zh-CN', 'dialog_group_actions_unrepresent_tooltip'));
test('upstream #901 ja table_friendList_no', () => checkMessage('ja', 'table_friendList_no'));
test('upstream #921 zh-CN view_settings_appearance_side_panel_sorting_private_to_bottom', () => checkMessage('zh-CN', 'view_settings_appearance_side_panel_sorting_private_to_bottom'));
test('upstream #929 ru dialog_user_actions_send_boop', () => checkMessage('ru', 'dialog_user_actions_send_boop'));
test('upstream #930 es view_settings_appearance_side_panel_sorting_time_in_instance', () => checkMessage('es', 'view_settings_appearance_side_panel_sorting_time_in_instance'));
test('upstream #964 ja dialog_avatar_actions_create_impostor', () => checkMessage('ja', 'dialog_avatar_actions_create_impostor'));
test('upstream #976 es view_favorite_copy_tooltip', () => checkMessage('es', 'view_favorite_copy_tooltip'));
test('upstream #987 zh-CN dialog_gallery_icons_recommended_image_size', () => checkMessage('zh-CN', 'dialog_gallery_icons_recommended_image_size'));
test('upstream #995 zh-CN dialog_world_actions_delete_persistent_data', () => checkMessage('zh-CN', 'dialog_world_actions_delete_persistent_data'));
test('upstream #997 zh-CN dialog_config_json_fpv_steadycam_fov', () => checkMessage('zh-CN', 'dialog_config_json_fpv_steadycam_fov'));
test('upstream #1008 ru dialog_user_badges_assigned', () => checkMessage('ru', 'dialog_user_badges_assigned'));
test('upstream #1009 ja dialog_user_groups_leave_group_tooltip', () => checkMessage('ja', 'dialog_user_groups_leave_group_tooltip'));
test('upstream #1013 zh-CN dialog_group_members_friends_only', () => checkMessage('zh-CN', 'dialog_group_members_friends_only'));
test('upstream #1018 ja message_file_not_image', () => checkMessage('ja', 'message_file_not_image'));
test('upstream #1022 ja api_status_code_101', () => checkMessage('ja', 'api_status_code_101'));
test('upstream #1032 zh-CN api_status_code_505', () => checkMessage('zh-CN', 'api_status_code_505'));
test('upstream #1050 zh-CN view_settings_notifications_notifications_conditions_inside_vrchat', () => checkMessage('zh-CN', 'view_settings_notifications_notifications_conditions_inside_vrchat'));
test('upstream #1055 zh-CN message_avatar_change_moderation_failed', () => checkMessage('zh-CN', 'message_avatar_change_moderation_failed'));
test('upstream #1059 zh-TW api_status_code_526', () => checkMessage('zh-TW', 'api_status_code_526'));
test('upstream #1061 ja dialog_world_info_labs_publication_date', () => checkMessage('ja', 'dialog_world_info_labs_publication_date'));
test('upstream #1063 ru api_status_code_100', () => checkMessage('ru', 'api_status_code_100'));
test('upstream #1070 es dialog_user_groups_leave_group_tooltip', () => checkMessage('es', 'dialog_user_groups_leave_group_tooltip'));
test('upstream #1071 cs dialog_user_info_last_join', () => checkMessage('cs', 'dialog_user_info_last_join'));
test('upstream #1073 ko view_profile_profile_vrchat_credits', () => checkMessage('ko', 'view_profile_profile_vrchat_credits'));
test('upstream #1092 zh-CN message_vrcx_updater_checking_hash', () => checkMessage('zh-CN', 'message_vrcx_updater_checking_hash'));
test('upstream #1109 zh-TW message_vrcx_updater_checking_hash', () => checkMessage('zh-TW', 'message_vrcx_updater_checking_hash'));
test('upstream #1111 zh-TW view_notification_filters_moderation_report_closed', () => checkMessage('zh-TW', 'view_notification_filters_moderation_report_closed'));
test('upstream #1115 ja dialog_avatar_actions_regenerate_impostor', () => checkMessage('ja', 'dialog_avatar_actions_regenerate_impostor'));
test('upstream #1121 ru view_friend_log_filters_Friend', () => checkMessage('ru', 'view_friend_log_filters_Friend'));
test('upstream #1125 ja view_friend_log_filters_FriendRequest', () => checkMessage('ja', 'view_friend_log_filters_FriendRequest'));
test('upstream #1146 ja nav_tooltip_charts', () => checkMessage('ja', 'nav_tooltip_charts'));
test('upstream #1148 es dialog_new_instance_access_type_invite', () => checkMessage('es', 'dialog_new_instance_access_type_invite'));
test('upstream #1151 zh-CN dialog_group_members_unsubscribed_announcements', () => checkMessage('zh-CN', 'dialog_group_members_unsubscribed_announcements'));
test('upstream #1184 ru dialog_new_instance_content_pedestals', () => checkMessage('ru', 'dialog_new_instance_content_pedestals'));
test('upstream #1194 ja dialog_user_info_instance_disabled_content', () => checkMessage('ja', 'dialog_user_info_instance_disabled_content'));
test('upstream #1197 ja view_settings_general_automation_no_friends', () => checkMessage('ja', 'view_settings_general_automation_no_friends'));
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

// These actions fell back to English before the French additions from PR 1772.
test('upstream #1772 French action labels and relocation parameters', () => {
	expect(m.common_actions_delete({}, { locale: 'fr' })).toBe('Supprimer');
	expect(m.common_actions_cancel({}, { locale: 'fr' })).toBe('Annuler');
	expect(m.common_feature_relocated_description({ feature: 'Test' }, { locale: 'fr' })).toContain('Utilisez Test');
});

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
