<script lang="ts">
	import { onMount, untrack } from 'svelte';
	import { Tabs as TabsPrimitive } from 'bits-ui';
	import { m } from '#lib/paraglide/messages.js';
	import { TAB_TRIGGER } from '#lib/details.js';
	import AdvancedTab from '#lib/components/settings/advanced-tab.svelte';
	import IntegrationsTab from '#lib/components/settings/integrations-tab.svelte';
	import InterfaceTab from '#lib/components/settings/interface-tab.svelte';
	import MediaTab from '#lib/components/settings/media-tab.svelte';
	import NotificationsTab from '#lib/components/settings/notifications-tab.svelte';
	import SocialTab from '#lib/components/settings/social-tab.svelte';
	import SystemTab from '#lib/components/settings/system-tab.svelte';
	import VoiceTab from '#lib/components/settings/voice-tab.svelte';
	import VrTab from '#lib/components/settings/vr-tab.svelte';
	import { loadPrimaryPassword } from '#lib/api/primary-password.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { accountSettings } from '#lib/settings/account-settings.svelte.js';

	// The original's Settings tabs, in its order, each its own component. The account's app
	// settings, which several tabs show, are read here once per account (accountSettings).
	const SETTINGS_TABS = [
		{ value: 'system', get label() { return m.view_settings_category_system(); } },
		{ value: 'interface', get label() { return m.view_settings_category_interface(); } },
		{ value: 'social', get label() { return m.view_settings_category_social(); } },
		{ value: 'notifications', get label() { return m.view_settings_category_notifications(); } },
		{ value: 'voice', get label() { return m.voice_control_tab(); } },
		{ value: 'vr', get label() { return m.view_settings_category_vr(); } },
		{ value: 'media', get label() { return m.view_settings_category_media(); } },
		{ value: 'integrations', get label() { return m.view_settings_integrations_header(); } },
		{ value: 'advanced', get label() { return m.side_panel_settings_advanced(); } }
	];
	let activeTab = $state('system');

	onMount(loadPrimaryPassword);
	$effect(() => {
		void vrchatAuth.ownerUserId;
		untrack(() => accountSettings.load());
	});
</script>

<svelte:head>
	<title>Settings · VRCXD</title>
</svelte:head>

<div class="mx-auto flex w-full max-w-2xl flex-col">
	<div class="shrink-0 p-1.5">
		<span class="text-lg font-semibold text-foreground">{m.view_login_settings()}</span>
	</div>

	<TabsPrimitive.Root bind:value={activeTab} class="flex min-h-0 w-full min-w-0 flex-col">
		<div class="relative flex w-full min-w-0 shrink-0 items-center border-b border-border">
			<TabsPrimitive.List class="relative flex w-full items-center gap-1 overflow-x-auto">
				{#each SETTINGS_TABS as item (item.value)}
					<TabsPrimitive.Trigger value={item.value} class={TAB_TRIGGER}>{item.label}</TabsPrimitive.Trigger>
				{/each}
			</TabsPrimitive.List>
		</div>
		<TabsPrimitive.Content value="system" class="pt-2 outline-none">
			<SystemTab />
		</TabsPrimitive.Content>
		<TabsPrimitive.Content value="interface" class="pt-2 outline-none">
			<InterfaceTab />
		</TabsPrimitive.Content>
		<TabsPrimitive.Content value="social" class="pt-2 outline-none">
			<SocialTab />
		</TabsPrimitive.Content>
		<TabsPrimitive.Content value="notifications" class="pt-2 outline-none">
			<NotificationsTab />
		</TabsPrimitive.Content>
		<TabsPrimitive.Content value="voice" class="pt-2 outline-none">
			<VoiceTab />
		</TabsPrimitive.Content>
		<TabsPrimitive.Content value="vr" class="pt-2 outline-none">
			<VrTab />
		</TabsPrimitive.Content>
		<TabsPrimitive.Content value="media" class="pt-2 outline-none">
			<MediaTab />
		</TabsPrimitive.Content>
		<TabsPrimitive.Content value="integrations" class="pt-2 outline-none">
			<IntegrationsTab />
		</TabsPrimitive.Content>
		<TabsPrimitive.Content value="advanced" class="pt-2 outline-none">
			<AdvancedTab />
		</TabsPrimitive.Content>
	</TabsPrimitive.Root>
</div>
