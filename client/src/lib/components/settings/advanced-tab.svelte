<script lang="ts">
	import { toast } from 'svelte-sonner';
	import { m } from '#lib/paraglide/messages.js';
	import { SUBTEXT_MUTED } from '#lib/details.js';
	import MultiSelect from '#lib/components/common/multi-select.svelte';
	import ActionDialogs, { type Confirming, type Prompting } from '#lib/components/dialogs/action-dialogs.svelte';
	import CustomLogs from '#lib/components/settings/custom-logs.svelte';
	import DatabaseCleanup from '#lib/components/settings/database-cleanup.svelte';
	import LegacyImport from '#lib/components/settings/legacy-import.svelte';
	import SettingsGroup from '#lib/components/settings/settings-group.svelte';
	import SettingsItem from '#lib/components/settings/settings-item.svelte';
	import SettingsSelect from '#lib/components/settings/settings-select.svelte';
	import SettingsSwitch from '#lib/components/settings/settings-switch.svelte';
	import SlowRequests from '#lib/components/settings/slow-requests.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import { Switch } from '#lib/components/ui/switch/index.js';
	import { openFolder } from '#lib/agent/agent.js';
	import { api, ApiError } from '#lib/api/client.js';
	import { primaryPassword, togglePrimaryPassword } from '#lib/api/primary-password.svelte.js';
	import { AUTO_LOGIN_DELAY_PATTERN, clampAutoLoginDelay } from '#lib/api/saved-logins.js';
	import type { AccountSettings } from '#lib/api/types.js';
	import { ownPath, vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { toastError } from '#lib/helpers/feedback.js';
	import { SWITCH_AVATAR_CONFIRM_KEY } from '#lib/instances/launch-command.js';
	import { agentCan, desktop } from '#lib/agent/desktop.svelte.js';
	import { HUD_FILTERS, hudFilterLabel } from '#lib/notifications/noty.js';
	import { PHOTON_EVENT_TYPES } from '#lib/photon/photon.svelte.js';
	import { accountSettings } from '#lib/settings/account-settings.svelte.js';
	import { errorReporting } from '#lib/settings/error-reporting.svelte.js';
	import { gameLogSwitchAction } from '#lib/settings/game-log-switch.js';
	import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';

	// The settings page's Advanced tab: the game's own options, the Photon HUDs, the progress pie,
	// security, auto login, the app launcher, the database, launch commands and diagnostics.
	const settings = $derived(accountSettings.settings);
	const saveSettings = (patch: Partial<AccountSettings>) => accountSettings.save(patch);
	// The Database group: the original's table sizes, from the server, on Refresh.
	const TABLE_SIZE_ROWS = [
		['gps', 'GPS:'],
		['status', 'Status:'],
		['bio', 'Bio:'],
		['avatar', 'Avatar:'],
		['onlineOffline', 'Online/Offline:'],
		['friendLogHistory', 'Friend Log History:'],
		['notification', 'Notifications:'],
		['location', 'Location:'],
		['joinLeave', 'Join/Leave:'],
		['portalSpawn', 'Portal Spawn:'],
		['videoPlay', 'Video Play:'],
		['event', 'Event:']
	] as const;
	let tableSizes = $state<Record<string, number> | null>(null);
	let tableSizesLoading = $state(false);
	async function loadTableSizes() {
		tableSizesLoading = true;
		try {
			tableSizes = await api.get<Record<string, number>>('/1/database/table-sizes');
		} catch (err) {
			toastError(err);
		} finally {
			tableSizesLoading = false;
		}
	}

	// The original's showConfirmationOnSwitchAvatar, per browser.
	let switchAvatarConfirm = $state(readSetting(SWITCH_AVATAR_CONFIRM_KEY, false));

	// The original's Online Users row (upstream issue 122): VRChat's online user and active instance counts.
	let onlineUsers = $state<{ users: number; instances?: number | null } | null>(null);
	let onlineUsersError = $state('');

	async function refreshOnlineUsers() {
		if (!vrchatAuth.ownerUserId) return;
		onlineUsersError = '';
		try {
			onlineUsers = await api.get<{ users: number; instances?: number | null }>(ownPath('/online-users'));
		} catch (err) {
			onlineUsersError = ApiError.from(err).message;
		}
	}

	const openOnPc = (folder: Parameters<typeof openFolder>[0]) => openFolder(folder).catch(toastError);

	// The original's disableGameLogDialog. The server refuses it too while VRChat runs on the PC.
	let confirming = $state<Confirming | undefined>();
	async function saveGameLogDisabled(disabled: boolean) {
		await saveSettings({ gameLogDisabled: disabled });
		const failure = accountSettings.error;
		if (!failure) return;
		await accountSettings.load();
		toast.error(failure);
	}
	function toggleGameLog() {
		switch (gameLogSwitchAction(settings?.gameLogDisabled ?? false, desktop.gameRunning)) {
			case 'refuse':
				toast.error(m.message_gamelog_vrchat_must_be_closed());
				break;
			case 'confirm':
				confirming = { title: m.confirm_title(), description: m.confirm_disable_gamelog(), run: () => saveGameLogDisabled(true) };
				break;
			case 'save':
				void saveGameLogDisabled(false);
				break;
		}
	}

	// The original's promptAutoLoginDelaySeconds.
	let prompting = $state<Prompting | undefined>();
	function promptAutoLoginDelaySeconds() {
		if (!settings) return;
		prompting = {
			title: m.prompt_auto_login_delay_header(),
			description: m.prompt_auto_login_delay_description(),
			value: String(settings.autoLoginDelaySeconds),
			numeric: true,
			allowEmpty: true,
			errorMessage: m.prompt_auto_login_delay_input_error(),
			run: async (value) => {
				if (!AUTO_LOGIN_DELAY_PATTERN.test(value)) return void toast.error(m.prompt_auto_login_delay_input_error());
				prompting = undefined;
				await saveSettings({ autoLoginDelaySeconds: clampAutoLoginDelay(value) });
			}
		};
	}
</script>

<div class="flex flex-col gap-10 py-2">
	{#if settings}
		<SettingsGroup title={m.view_settings_category_advanced()}>
			<SettingsSwitch label={m.view_settings_advanced_advanced_relaunch_vrchat_header()} description={m.view_settings_advanced_advanced_relaunch_vrchat_description()} checked={settings.relaunchVrchatAfterCrash} onchange={(v) => saveSettings({ relaunchVrchatAfterCrash: v })} />
			<SettingsSwitch label={m.view_settings_advanced_advanced_vrchat_quit_fix_header()} description={m.view_settings_advanced_advanced_vrchat_quit_fix_description()} checked={settings.vrcQuitFix} onchange={(v) => saveSettings({ vrcQuitFix: v })} />
			<SettingsSwitch label={m.view_settings_advanced_advanced_auto_cache_management_header()} description={m.view_settings_advanced_advanced_auto_cache_management_description()} checked={settings.autoSweepVrchatCache} onchange={(v) => saveSettings({ autoSweepVrchatCache: v })} />
			<SettingsSwitch label={m.view_settings_advanced_advanced_self_invite_header()} description={m.view_settings_advanced_advanced_self_invite_description()} checked={settings.selfInviteOverride} onchange={(v) => saveSettings({ selfInviteOverride: v })} />
			<SettingsSwitch label={m.view_settings_general_logging_resource_load()} checked={settings.logResourceLoad} onchange={(v) => saveSettings({ logResourceLoad: v })} />
			<SettingsSwitch label={`${m.view_settings_advanced_advanced_cache_debug_disable_gamelog()} ${m.view_settings_advanced_advanced_cache_debug_disable_gamelog_notice()}`} checked={settings.gameLogDisabled} onchange={toggleGameLog} />
			<SettingsSwitch label={m.view_settings_advanced_advanced_cache_debug_udon_exception_logging()} description="Written to the server's log" checked={settings.udonExceptionLogging} onchange={(v) => saveSettings({ udonExceptionLogging: v })} />
		</SettingsGroup>
		<CustomLogs />
		<SettingsGroup title={m.view_settings_advanced_photon_header()}>
			{#if agentCan('ipc_waiting')}
				<p class="text-sm text-destructive">{m.ipc_waiting()}</p>
			{:else if agentCan('ipc_listening')}
				<p class={SUBTEXT_MUTED}>{m.ipc_listening()}</p>
			{/if}
			{#if !agentCan('openvr')}<p class={SUBTEXT_MUTED}>The Photon HUDs are drawn by the VRCXD agent's SteamVR overlay.</p>{/if}
			<SettingsSwitch label={m.view_settings_advanced_photon_event_hud_enable()} description={m.view_settings_advanced_photon_event_hud_enable_tooltip()} checked={settings.photonEventOverlay} disabled={!settings.openVr} onchange={(v) => saveSettings({ photonEventOverlay: v })} />
			<SettingsSelect label={m.view_settings_advanced_photon_event_hud_filter()} options={HUD_FILTERS} value={settings.photonEventOverlayFilter} selected={hudFilterLabel(settings.photonEventOverlayFilter)} disabled={!settings.openVr || !settings.photonEventOverlay} onchange={(v) => saveSettings({ photonEventOverlayFilter: v })} />
			<SettingsItem label={m.view_settings_advanced_photon_event_hud_message_timeout()}>
				<Input type="number" class="h-8 w-32" min={0} step={1} disabled={!settings.openVr} value={settings.photonOverlayMessageTimeout / 1000} onchange={(e) => saveSettings({ photonOverlayMessageTimeout: Math.max(0, Math.round(Number(e.currentTarget.value) * 1000)) || 6000 })} />
			</SettingsItem>
			<SettingsItem label={m.view_settings_advanced_photon_event_hud_type_filter_placeholder()}>
				<MultiSelect class="w-55" values={settings.photonEventTypeOverlayFilter} options={PHOTON_EVENT_TYPES.map((type) => ({ value: type, label: type }))} placeholder={m.view_settings_advanced_photon_event_hud_type_filter_placeholder()} onchange={(types) => saveSettings({ photonEventTypeOverlayFilter: types })} />
			</SettingsItem>
			<SettingsSwitch label={m.view_settings_advanced_photon_timeout_hud_enable()} description={m.view_settings_advanced_photon_timeout_hud_enable_tooltip()} checked={settings.timeoutHudOverlay} disabled={!settings.openVr} onchange={(v) => saveSettings({ timeoutHudOverlay: v })} />
			<SettingsSelect label={m.view_settings_advanced_photon_timeout_hud_filter()} options={HUD_FILTERS} value={settings.timeoutHudOverlayFilter} selected={hudFilterLabel(settings.timeoutHudOverlayFilter)} disabled={!settings.openVr || !settings.timeoutHudOverlay} onchange={(v) => saveSettings({ timeoutHudOverlayFilter: v })} />
			<SettingsItem label={m.view_settings_advanced_photon_timeout_hud_timeout_threshold()}>
				<Input type="number" class="h-8 w-32" min={1} step={1} disabled={!settings.openVr} value={settings.photonLobbyTimeoutThreshold / 1000} onchange={(e) => saveSettings({ photonLobbyTimeoutThreshold: Math.max(1000, Math.round(Number(e.currentTarget.value) * 1000)) || 6000 })} />
			</SettingsItem>
		</SettingsGroup>
		<SettingsGroup title={m.view_settings_advanced_advanced_video_progress_pie_header()}>
			<SettingsSwitch label={m.view_settings_advanced_advanced_video_progress_pie_enable()} description={m.view_settings_advanced_advanced_video_progress_pie_enable_tooltip()} checked={settings.progressPie} disabled={!settings.openVr} onchange={(v) => saveSettings({ progressPie: v })} />
			<SettingsSwitch label={m.view_settings_advanced_advanced_video_progress_pie_dance_world_only()} checked={settings.progressPieFilter} disabled={!settings.openVr || !settings.progressPie} onchange={(v) => saveSettings({ progressPieFilter: v })} />
		</SettingsGroup>
		<SettingsGroup title={m.view_settings_advanced_groups_security_header()}>
			<SettingsSwitch label={m.view_settings_advanced_advanced_primary_password_header()} description={m.view_settings_advanced_advanced_primary_password_description()} checked={primaryPassword.enabled} onchange={(v) => togglePrimaryPassword(v)} />
		</SettingsGroup>
		<SettingsGroup title={m.view_settings_general_logging_header()}>
			<SettingsSwitch label={m.view_settings_general_logging_auto_login_delay()} checked={settings.autoLoginDelayEnabled} onchange={(v) => saveSettings({ autoLoginDelayEnabled: v })} />
			{#if settings.autoLoginDelayEnabled}
				<SettingsItem label={m.view_settings_general_logging_auto_login_delay_button()}>
					<Button size="sm" variant="outline" onclick={promptAutoLoginDelaySeconds}>{m.view_settings_general_logging_auto_login_delay_button()}</Button>
				</SettingsItem>
			{/if}
		</SettingsGroup>
		{#if desktop.os !== 'linux'}
			<SettingsGroup title={m.view_settings_advanced_advanced_app_launcher_header()}>
				<SettingsItem label={m.view_settings_advanced_advanced_app_launcher_folder()}>
					<Button size="sm" variant="outline" disabled={!agentCan('folders')} onclick={() => openOnPc('shortcuts')}>{m.view_settings_advanced_advanced_app_launcher_folder()}</Button>
				</SettingsItem>
				<SettingsSwitch label={m.view_settings_advanced_advanced_remote_database_enable()} description={m.view_settings_advanced_advanced_app_launcher_folder_tooltip()} checked={settings.enableAppLauncher} onchange={(v) => saveSettings({ enableAppLauncher: v })} />
				<SettingsSwitch label={m.view_settings_advanced_advanced_app_launcher_auto_close()} checked={settings.enableAppLauncherAutoClose} onchange={(v) => saveSettings({ enableAppLauncherAutoClose: v })} />
				<SettingsSwitch label={m.view_settings_advanced_advanced_app_launcher_run_process_once()} checked={settings.enableAppLauncherRunProcessOnce} onchange={(v) => saveSettings({ enableAppLauncherRunProcessOnce: v })} />
			</SettingsGroup>
		{/if}
		<SettingsGroup title={m.view_settings_advanced_groups_database_header()}>
			{#snippet description()}Rows the server holds for every account, counted as the original's SQLite Table Size.{/snippet}
			<SettingsItem label={m.dialog_note_export_refresh()}>
				<Button size="sm" variant="outline" disabled={tableSizesLoading} onclick={loadTableSizes}>{m.dialog_note_export_refresh()}</Button>
			</SettingsItem>
			<div class="flex flex-col gap-1 text-sm">
				{#each TABLE_SIZE_ROWS as [key, label] (key)}
					<span>{label} <span>{(tableSizes?.[key] ?? 0).toLocaleString()}</span></span>
				{/each}
			</div>
		</SettingsGroup>
		<DatabaseCleanup value={settings.avatarAutoCleanup ?? 'Off'} onchange={(v) => saveSettings({ avatarAutoCleanup: v })} />
		<LegacyImport />
		<SettingsGroup title={m.view_settings_advanced_advanced_launch_commands_header()}>
			<SettingsSwitch label={m.view_settings_advanced_advanced_launch_commands_show_confirmation_on_switch_avatar_enable()} description={m.view_settings_advanced_advanced_launch_commands_show_confirmation_on_switch_avatar_tooltip()} checked={switchAvatarConfirm} onchange={(v) => { switchAvatarConfirm = v; storeSetting(SWITCH_AVATAR_CONFIRM_KEY, v); }} />
			<div class="flex flex-wrap gap-2 px-1">
				<Button size="sm" variant="outline" href="https://github.com/vrcx-team/VRCX/wiki/Launch-parameters-&-VRCX.json" target="_blank" rel="noopener noreferrer">{m.view_settings_advanced_advanced_launch_commands_docs()}</Button>
				<Button size="sm" variant="outline" href="https://github.com/Myrkie/open-in-vrcx" target="_blank" rel="noopener noreferrer">{m.view_settings_advanced_advanced_launch_commands_website_userscript()}</Button>
			</div>
		</SettingsGroup>
		<SettingsGroup title={m.view_settings_advanced_groups_diagnostics_header()}>
			<SettingsItem label={m.view_profile_game_info_online_users()}>
				<div class="flex items-center gap-2">
					{#if onlineUsers}
						<span class="text-sm text-muted-foreground">{onlineUsers.users} users online.</span>
						{#if onlineUsers.instances != null}<span class="text-sm text-muted-foreground">{onlineUsers.instances} active instances.</span>{/if}
					{/if}
					{#if onlineUsersError}<span class="text-sm text-destructive">{onlineUsersError}</span>{/if}
					<Button size="sm" variant="outline" disabled={!vrchatAuth.ownerUserId} onclick={refreshOnlineUsers}>{m.dialog_note_export_refresh()}</Button>
				</div>
			</SettingsItem>
			<SlowRequests />
		</SettingsGroup>
	{/if}
	{#if errorReporting.available}
		<SettingsGroup title={m.view_settings_advanced_groups_nightly_header()}>
			<SettingsItem label={m.view_settings_advanced_advanced_anonymous_error_reporting_header()} description={m.view_settings_advanced_advanced_anonymous_error_reporting_description()} toggle>
				<Switch bind:checked={() => errorReporting.enabled, () => void errorReporting.toggle()} aria-label={m.view_settings_advanced_advanced_anonymous_error_reporting_header()} />
			</SettingsItem>
		</SettingsGroup>
	{/if}
</div>

<ActionDialogs bind:prompting bind:confirming />
