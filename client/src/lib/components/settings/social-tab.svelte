<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import MultiSelect from '#lib/components/common/multi-select.svelte';
	import SafeAvatarSetting from '#lib/components/settings/safe-avatar-setting.svelte';
	import SettingsGroup from '#lib/components/settings/settings-group.svelte';
	import SettingsItem from '#lib/components/settings/settings-item.svelte';
	import SettingsSelect from '#lib/components/settings/settings-select.svelte';
	import SettingsSwitch from '#lib/components/settings/settings-switch.svelte';
	import { Input } from '#lib/components/ui/input/index.js';
	import { Textarea } from '#lib/components/ui/textarea/index.js';
	import { recentActions } from '#lib/api/recent-actions.svelte.js';
	import type { AccountSettings } from '#lib/api/types.js';
	import { accountSettings } from '#lib/settings/account-settings.svelte.js';

	// The settings page's Social tab: the recent action cooldown, the safe avatar, friend requests and favorites.
	const settings = $derived(accountSettings.settings);
	const saveSettings = (patch: Partial<AccountSettings>) => accountSettings.save(patch);

	// The values are the server's TrustLevel names. Nobody ranks below Visitor, so it is not offered.
	const trustRanks = $derived([
		{ value: 'Off', label: m.view_settings_decline_trust_rank_off() },
		{ value: 'New User', label: m.view_settings_appearance_user_colors_trust_levels_new_user() },
		{ value: 'User', label: m.view_settings_appearance_user_colors_trust_levels_user() },
		{ value: 'Known User', label: m.view_settings_appearance_user_colors_trust_levels_known_user() },
		{ value: 'Trusted User', label: m.view_settings_appearance_user_colors_trust_levels_trusted_user() }
	]);
</script>

<div class="flex flex-col gap-10 py-2">
	{#if settings}
		<SettingsGroup title={m.view_settings_social_interaction_header()}>
			<SettingsSwitch label={m.view_settings_appearance_user_dialog_recent_action_cooldown()} description={m.view_settings_appearance_user_dialog_recent_action_cooldown_description()} checked={recentActions.enabled} onchange={(v) => (recentActions.enabled = v)} />
			{#if recentActions.enabled}
				<SettingsItem label={m.view_settings_appearance_user_dialog_recent_action_cooldown_minutes()}>
					<Input type="number" min="1" max="1440" step="1" class="w-32" value={recentActions.minutes} onchange={(e) => (recentActions.minutes = Number(e.currentTarget.value))} />
				</SettingsItem>
			{/if}
		</SettingsGroup>
		<SafeAvatarSetting current={settings.safeAvatarId ?? null} />
		<SettingsGroup title={m.view_settings_social_friend_requests_header()}>
			{#if accountSettings.error}
				<p class="text-sm text-destructive">{accountSettings.error}</p>
			{/if}
			<SettingsSwitch label={m.view_settings_general_friend_requests_header()} description={m.view_settings_general_friend_requests_header_tooltip()} checked={settings.autoDeclineFriendRequests} onchange={(v) => saveSettings({ autoDeclineFriendRequests: v })} />
			<SettingsSwitch label={m.view_settings_decline_brief_visits()} description={m.view_settings_decline_brief_visits_hint()} checked={settings.autoDeclineBriefVisits} disabled={!settings.autoDeclineFriendRequests} onchange={(v) => saveSettings({ autoDeclineBriefVisits: v })} />
			{#if settings.autoDeclineFriendRequests && settings.autoDeclineBriefVisits}
				<SettingsItem label={m.view_settings_decline_visit_minutes()}>
					<Input type="number" aria-label={m.view_settings_decline_visit_minutes()} min="1" max="1440" step="1" required class="w-32" value={settings.autoDeclineVisitMinutes ?? 1}
						onchange={(e) => {
							const input = e.currentTarget;
							if (input.validity.valid) void saveSettings({ autoDeclineVisitMinutes: input.valueAsNumber });
							else input.value = String(settings.autoDeclineVisitMinutes ?? 1);
						}} />
				</SettingsItem>
			{/if}
			<SettingsSwitch label={m.view_settings_decline_outside_instance()} description={m.view_settings_decline_outside_instance_hint()} checked={settings.autoDeclineOutsideInstance ?? false} disabled={!settings.autoDeclineFriendRequests} onchange={(v) => saveSettings({ autoDeclineOutsideInstance: v })} />
			{#if settings.autoDeclineFriendRequests}
				<SettingsItem label={m.view_settings_decline_account_age()} description={m.view_settings_decline_account_age_hint()}>
					<Input type="number" aria-label={m.view_settings_decline_account_age()} min="0" max="3650" step="1" required class="w-32" value={settings.autoDeclineMinAccountAgeDays ?? 0}
						onchange={(e) => {
							const input = e.currentTarget;
							if (input.validity.valid) void saveSettings({ autoDeclineMinAccountAgeDays: input.valueAsNumber });
							else input.value = String(settings.autoDeclineMinAccountAgeDays ?? 0);
						}} />
				</SettingsItem>
				<SettingsSelect label={m.view_settings_decline_trust_rank()} description={m.view_settings_decline_trust_rank_hint()} options={trustRanks} value={settings.autoDeclineMinTrustLevel ?? 'Off'} onchange={(v) => saveSettings({ autoDeclineMinTrustLevel: v })} />
				<SettingsItem label={m.view_settings_decline_keywords()} description={m.view_settings_decline_keywords_hint()}>
					<Textarea aria-label={m.view_settings_decline_keywords()} rows={3} class="max-h-40 w-48 resize-none" value={(settings.autoDeclineKeywords ?? []).join('\n')}
						onchange={(e) => saveSettings({ autoDeclineKeywords: e.currentTarget.value.split('\n').map((k) => k.trim()).filter(Boolean) })} />
				</SettingsItem>
				<p class="text-xs text-muted-foreground">{m.view_settings_decline_filters_note()}</p>
			{/if}
		</SettingsGroup>
		<SettingsGroup title={m.dialog_world_info_favorites()}>
			<SettingsItem label={m.view_settings_general_favorites_header()} description={m.view_settings_general_favorites_header_tooltip()}>
				<MultiSelect class="w-48" values={settings.favoriteFriendGroups} options={accountSettings.friendGroupOptions} placeholder={m.view_settings_general_favorites_group_placeholder()} onchange={(v) => saveSettings({ favoriteFriendGroups: v })} />
			</SettingsItem>
		</SettingsGroup>
	{/if}
</div>
