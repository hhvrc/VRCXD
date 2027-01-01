<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { AVATAR_REMOTE_DATABASE, remoteAvatarLookupEnabled, setRemoteAvatarLookup } from '#lib/content/avatar-providers.js';
	import Languages from '@lucide/svelte/icons/languages';
	import { SUBTEXT_MUTED } from '#lib/details.js';
	import McpCredentials from '#lib/components/settings/mcp-credentials.svelte';
	import SettingsGroup from '#lib/components/settings/settings-group.svelte';
	import SettingsItem from '#lib/components/settings/settings-item.svelte';
	import SettingsSwitch from '#lib/components/settings/settings-switch.svelte';
	import TranslationApiDialog from '#lib/components/settings/translation-api-dialog.svelte';
	import VrchatConfigDialog from '#lib/components/tools/vrchat-config-dialog.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import type { AccountSettings } from '#lib/api/types.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { agentCan } from '#lib/agent/desktop.svelte.js';
	import { accountSettings } from '#lib/settings/account-settings.svelte.js';
	import { translation } from '#lib/settings/translation.svelte.js';

	// The settings page's Integrations tab: Discord Rich Presence, the translation API, the
	// YouTube API key and the assistants' MCP credentials.
	const settings = $derived(accountSettings.settings);
	const saveSettings = (patch: Partial<AccountSettings>) => accountSettings.save(patch);
	let vrchatConfigOpen = $state(false);
	let translationOpen = $state(false);
	let remoteAvatars = $state(remoteAvatarLookupEnabled());
</script>

<svelte:window onstorage={(event) => {
	if (event.key === AVATAR_REMOTE_DATABASE || event.key === null) remoteAvatars = remoteAvatarLookupEnabled();
}} />

<div class="flex flex-col gap-10 py-2">
	{#if settings}
		<SettingsGroup title={m.view_settings_discord_presence_discord_presence_header()}>
			{#snippet description()}
				<p class="m-0">{m.view_settings_discord_presence_discord_presence_description()}</p>
				<button type="button" class="m-0 cursor-pointer text-left transition-colors hover:text-foreground" onclick={() => (vrchatConfigOpen = true)}>{m.view_settings_discord_presence_discord_presence_enable_tooltip()}</button>
			{/snippet}
			{#if !agentCan('discord')}
				<p class={SUBTEXT_MUTED}>Discord Rich Presence needs the VRCXD agent on your PC, with Discord running there.</p>
			{/if}
				<SettingsSwitch label={m.view_settings_discord_presence_discord_presence_enable()} checked={settings.discordActive} onchange={(v) => saveSettings({ discordActive: v })} />
				<SettingsSwitch label={m.view_settings_discord_presence_discord_presence_world_integration()} description={m.view_settings_discord_presence_discord_presence_world_integration_tooltip()} checked={settings.discordWorldIntegration} disabled={!settings.discordActive} onchange={(v) => saveSettings({ discordWorldIntegration: v })} />
				<SettingsSwitch label={m.view_settings_discord_presence_discord_presence_instance_type_player_count()} checked={settings.discordInstance} disabled={!settings.discordActive} onchange={(v) => saveSettings({ discordInstance: v })} />
				<SettingsSwitch label={m.view_settings_discord_presence_discord_presence_show_current_platform()} checked={settings.discordInstance ? settings.discordShowPlatform : settings.discordPlatformWithoutInstance} disabled={!settings.discordActive} onchange={(v) => saveSettings(settings.discordInstance ? { discordShowPlatform: v } : { discordPlatformWithoutInstance: v })} />
				<SettingsSwitch label={m.view_settings_discord_presence_show_age_gate()} checked={settings.discordShowAgeGate} disabled={!settings.discordActive} onchange={(v) => saveSettings({ discordShowAgeGate: v })} />
				<SettingsSwitch label={m.view_settings_discord_presence_discord_presence_show_details_in_private()} description={m.view_settings_discord_presence_discord_presence_show_details_in_private_tooltip()} checked={!settings.discordHideInvite} disabled={!settings.discordActive} onchange={(v) => saveSettings({ discordHideInvite: !v })} />
				<SettingsSwitch label={m.view_settings_discord_presence_discord_presence_join_button()} checked={settings.discordJoinButton} disabled={!settings.discordActive} onchange={(v) => saveSettings({ discordJoinButton: v })} />
				<SettingsSwitch label={m.view_settings_discord_presence_discord_presence_show_images()} checked={!settings.discordHideImage} disabled={!settings.discordActive} onchange={(v) => saveSettings({ discordHideImage: !v })} />
				<SettingsSwitch label={m.view_settings_discord_presence_discord_presence_show_media_images()} description={m.view_settings_discord_presence_discord_presence_show_media_images_tooltip()} checked={settings.discordMediaImage} disabled={!settings.discordActive || settings.discordHideImage} onchange={(v) => saveSettings({ discordMediaImage: v })} />
				<SettingsSwitch label={m.view_settings_discord_presence_discord_presence_display_world_name_as_discord_status()} description={m.view_settings_discord_presence_discord_presence_display_world_name_as_discord_status_tooltip()} checked={settings.discordWorldNameAsDiscordStatus} disabled={!settings.discordActive} onchange={(v) => saveSettings({ discordWorldNameAsDiscordStatus: v })} />
		</SettingsGroup>
	{/if}
	<SettingsGroup title={m.view_settings_advanced_advanced_remote_database_header()}>
		<SettingsSwitch
			label={m.view_settings_advanced_advanced_remote_database_enable()}
			description={m.view_settings_advanced_advanced_remote_database_automatic_lookup()}
			checked={remoteAvatars}
			onchange={(enabled) => {
				setRemoteAvatarLookup(enabled);
				remoteAvatars = remoteAvatarLookupEnabled();
			}}
		/>
	</SettingsGroup>
	<SettingsGroup title={m.view_settings_advanced_advanced_translation_api_header()}>
		<SettingsSwitch label={m.view_settings_advanced_photon_event_hud_enable()} description={m.view_settings_advanced_advanced_translation_api_enable_tooltip()} checked={translation.enabled.value} onchange={(v) => (translation.enabled.value = v)} />
		<SettingsItem label={m.view_settings_advanced_advanced_translation_api_translation_api_key()}>
			<Button size="sm" variant="outline" onclick={() => (translationOpen = true)}><Languages class="mr-1.5 h-4 w-4" />{m.view_settings_advanced_advanced_translation_api_translation_api_key()}</Button>
		</SettingsItem>
	</SettingsGroup>
	{#if settings}
		<SettingsGroup title={m.dialog_youtube_api_header()}>
			<SettingsSwitch label={m.view_settings_advanced_photon_event_hud_enable()} description={m.view_settings_advanced_advanced_youtube_api_enable_tooltip()} checked={settings.youtubeApi} onchange={(v) => saveSettings({ youtubeApi: v })} />
			<SettingsItem label={m.dialog_youtube_api_placeholder()} description={m.dialog_youtube_api_description()}>
				<div class="flex items-center gap-2">
					<Button size="sm" variant="ghost" href="https://smashballoon.com/doc/youtube-api-key/" target="_blank" rel="noopener noreferrer">{m.dialog_youtube_api_guide()}</Button>
					<Input type="password" class="h-8 w-64" maxlength={39} bind:value={accountSettings.youtubeKeyDraft} placeholder={m.dialog_youtube_api_placeholder()} onkeydown={(e) => e.key === 'Enter' && accountSettings.testYouTubeKey()} />
					<Button size="sm" variant="outline" disabled={accountSettings.testingYoutubeKey} onclick={() => accountSettings.testYouTubeKey()}>{accountSettings.testingYoutubeKey ? 'Testing...' : 'Test & Save'}</Button>
				</div>
			</SettingsItem>
		</SettingsGroup>
	{/if}
	{#if vrchatAuth.ownerUserId}
		{#key vrchatAuth.ownerUserId}
			<McpCredentials owner={vrchatAuth.ownerUserId} />
		{/key}
	{/if}
</div>

<VrchatConfigDialog bind:open={vrchatConfigOpen} />
<TranslationApiDialog bind:open={translationOpen} />
