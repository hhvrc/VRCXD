<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { SUBTEXT_MUTED } from '#lib/details.js';
	import FeedFiltersDialog from '#lib/components/settings/feed-filters-dialog.svelte';
	import NotificationPositionDialog from '#lib/components/settings/notification-position-dialog.svelte';
	import SettingsGroup from '#lib/components/settings/settings-group.svelte';
	import SettingsItem from '#lib/components/settings/settings-item.svelte';
	import SettingsSelect from '#lib/components/settings/settings-select.svelte';
	import SettingsSwitch from '#lib/components/settings/settings-switch.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import { Slider } from '#lib/components/ui/slider/index.js';
	import type { AccountSettings } from '#lib/api/types.js';
	import { agentCan, desktop } from '#lib/agent/desktop.svelte.js';
	import { canEditNotificationTimeout, VR_CONDITIONS } from '#lib/notifications/noty.js';
	import { notySettings } from '#lib/notifications/noty.svelte.js';
	import { accountSettings } from '#lib/settings/account-settings.svelte.js';
	import { vrOverlayChoice } from '#lib/settings/vr-overlay-choice.js';

	// The settings page's VR tab: the SteamVR overlay, the VR notifications and the wrist feed.
	const settings = $derived(accountSettings.settings);
	const overlayChoice = $derived(vrOverlayChoice(desktop.os));
	const saveSettings = (patch: Partial<AccountSettings>) => accountSettings.save(patch);
	let feedFiltersMode = $state<'' | 'noty' | 'wrist' | 'alarm'>('');
	let notificationPositionOpen = $state(false);
	// The wrist overlay's choices.
	const START_OVERLAY_WITH = [
		{ value: 'false', label: 'VRChat' },
		{ value: 'true', label: 'SteamVR' }
	];
	const OVERLAY_BUTTONS = [
		{ value: 'grip', get label() { return m.view_settings_wrist_overlay_steamvr_wrist_overlay_overlay_button_grip(); } },
		{ value: 'menu', get label() { return m.view_settings_wrist_overlay_steamvr_wrist_overlay_overlay_button_menu(); } }
	];
	const OVERLAY_HANDS = [
		{ value: '1', get label() { return m.view_settings_wrist_overlay_steamvr_wrist_overlay_display_overlay_on_left(); } },
		{ value: '2', get label() { return m.view_settings_wrist_overlay_steamvr_wrist_overlay_display_overlay_on_right(); } },
		{ value: '0', get label() { return m.view_settings_wrist_overlay_steamvr_wrist_overlay_display_overlay_on_both(); } }
	];
</script>

<div class="flex flex-col gap-10 py-2">
	{#if !agentCan('notifications')}<p class={SUBTEXT_MUTED}>{overlayChoice.ovrToolkit ? 'XSOverlay and OVR Toolkit' : 'WayVR'} notifications need the VRCXD agent on your PC.</p>{/if}
	<SettingsGroup title={m.view_settings_vr_vr_core_header()}>
		{#if !agentCan('openvr')}<p class={SUBTEXT_MUTED}>The SteamVR overlay needs the VRCXD agent on your PC.</p>{/if}
		{#if settings}
			<SettingsSwitch label={m.view_settings_notifications_notifications_steamvr_notifications_steamvr_overlay()} checked={settings.openVr} onchange={(v) => saveSettings({ openVr: v })} />
			<SettingsSelect label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_start_overlay_with()} options={START_OVERLAY_WITH} value={settings.openVrAlways ? 'true' : 'false'} disabled={!settings.openVr} onchange={(v) => saveSettings({ openVrAlways: v === 'true' })} />
		{/if}
		<SettingsSwitch label={overlayChoice.xsOverlayWayVr ? m.view_settings_notifications_notifications_steamvr_notifications_wayvr_notifications() : m.view_settings_notifications_notifications_steamvr_notifications_xsoverlay_notifications()} checked={notySettings.settings.xsNotifications} onchange={(v) => notySettings.set('xsNotifications', v)} />
		{#if overlayChoice.ovrToolkit}
			<SettingsSwitch label={m.view_settings_notifications_notifications_steamvr_notifications_ovrtoolkit_hud_notifications()} checked={notySettings.settings.ovrtHudNotifications} onchange={(v) => notySettings.set('ovrtHudNotifications', v)} />
			<SettingsSwitch label={m.view_settings_notifications_notifications_steamvr_notifications_ovrtoolkit_wrist_notifications()} checked={notySettings.settings.ovrtWristNotifications} onchange={(v) => notySettings.set('ovrtWristNotifications', v)} />
		{/if}
	</SettingsGroup>
	<SettingsGroup title={m.view_settings_vr_vr_notifications_header()}>
		<SettingsSelect
			label={m.view_settings_notifications_notifications_desktop_notifications_when_to_display_vr()}
			options={VR_CONDITIONS}
			value={notySettings.settings.overlayToast}
			disabled={(!notySettings.settings.overlayNotifications || !settings?.openVr) && !notySettings.settings.xsNotifications && !notySettings.settings.ovrtHudNotifications && !notySettings.settings.ovrtWristNotifications}
			onchange={(v) => notySettings.set('overlayToast', v)}
		/>
		<SettingsSwitch label={m.view_settings_notifications_notifications_steamvr_notifications_overlay_notifications()} checked={notySettings.settings.overlayNotifications} disabled={!settings?.openVr} onchange={(v) => notySettings.set('overlayNotifications', v)} />
		<SettingsItem label={m.view_settings_notifications_notifications_steamvr_notifications_notification_position()}>
			<Button size="sm" variant="outline" disabled={!notySettings.settings.overlayNotifications || !settings?.openVr} onclick={() => (notificationPositionOpen = true)}>{m.view_settings_notifications_notifications_steamvr_notifications_notification_position()}</Button>
		</SettingsItem>
		<SettingsItem label={m.view_settings_notifications_notifications_steamvr_notifications_notification_opacity()}>
			<div class="w-75 max-w-full pt-1">
				<Slider type="single" value={notySettings.settings.notificationOpacity} min={0} max={100} step={1} onValueChange={(v) => notySettings.set('notificationOpacity', v)} />
			</div>
		</SettingsItem>
		<SettingsItem label={m.view_settings_notifications_notifications_steamvr_notifications_notification_timeout()}>
			<Input type="number" class="h-8 w-32" min={0} step={1} disabled={!canEditNotificationTimeout(settings?.openVr, notySettings.settings)} value={notySettings.settings.notificationTimeout / 1000} onchange={(e) => notySettings.setNotificationTimeout(Number(e.currentTarget.value) || 0)} />
		</SettingsItem>
		<SettingsSwitch label={m.view_settings_notifications_notifications_steamvr_notifications_user_images()} description={m.view_settings_notifications_notifications_steamvr_notifications_user_images_description()} checked={notySettings.settings.imageNotifications} onchange={(v) => notySettings.set('imageNotifications', v)} />
	</SettingsGroup>
	<SettingsGroup title={m.view_settings_wrist_overlay_steamvr_wrist_overlay_header()}>
		<p class={SUBTEXT_MUTED}>{m.view_settings_wrist_overlay_steamvr_wrist_overlay_description()}</p>
		{#if settings}
			<SettingsSwitch label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_wrist_feed_overlay()} checked={settings.overlayWrist} disabled={!settings.openVr} onchange={(v) => saveSettings({ overlayWrist: v })} />
			<SettingsSelect label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_overlay_button()} options={OVERLAY_BUTTONS} value={settings.overlayButton ? 'menu' : 'grip'} disabled={!settings.openVr || !settings.overlayWrist} onchange={(v) => saveSettings({ overlayButton: v === 'menu' })} />
			<SettingsSelect label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_display_overlay_on()} options={OVERLAY_HANDS} value={String(settings.overlayHand)} disabled={!settings.openVr || !settings.overlayWrist} onchange={(v) => saveSettings({ overlayHand: Number(v) })} />
			<SettingsSwitch label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_hide_private_worlds()} checked={notySettings.settings.hidePrivateFromFeed} disabled={!settings.openVr || !settings.overlayWrist} onchange={(v) => notySettings.set('hidePrivateFromFeed', v)} />
			<SettingsSwitch label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_grey_background()} checked={notySettings.settings.wrist.background} disabled={!settings.openVr || !settings.overlayWrist} onchange={(v) => notySettings.setWrist('background', v)} />
			<SettingsSwitch label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_show_vr_devices()} checked={!notySettings.settings.wrist.hideDevices} disabled={!settings.openVr || !settings.overlayWrist} onchange={(v) => notySettings.setWrist('hideDevices', !v)} />
			<SettingsSwitch label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_minimal_feed_icons()} checked={notySettings.settings.wrist.minimal} disabled={!settings.openVr || !settings.overlayWrist} onchange={(v) => notySettings.setWrist('minimal', v)} />
			<SettingsSwitch label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_show_cpu_usage()} checked={notySettings.settings.wrist.cpuUsage} disabled={!settings.openVr || !settings.overlayWrist} onchange={(v) => notySettings.setWrist('cpuUsage', v)} />
			<SettingsSwitch label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_show_game_uptime()} checked={!notySettings.settings.wrist.hideUptime} disabled={!settings.openVr || !settings.overlayWrist} onchange={(v) => notySettings.setWrist('hideUptime', !v)} />
			<SettingsSwitch label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_show_pc_uptime()} checked={notySettings.settings.wrist.pcUptime} disabled={!settings.openVr || !settings.overlayWrist} onchange={(v) => notySettings.setWrist('pcUptime', v)} />
			<SettingsItem label={m.view_settings_wrist_overlay_steamvr_wrist_overlay_wrist_feed_filters()}>
				<Button size="sm" variant="outline" disabled={!settings.openVr || !settings.overlayWrist} onclick={() => (feedFiltersMode = 'wrist')}>{m.view_settings_wrist_overlay_steamvr_wrist_overlay_wrist_feed_filters()}</Button>
			</SettingsItem>
		{/if}
	</SettingsGroup>
</div>

<NotificationPositionDialog bind:open={notificationPositionOpen} />
<FeedFiltersDialog bind:mode={feedFiltersMode} />
