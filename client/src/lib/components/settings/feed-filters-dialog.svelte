<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import Info from '@lucide/svelte/icons/info';
	import TriangleAlert from '@lucide/svelte/icons/triangle-alert';
	import MultiSelect from '#lib/components/common/multi-select.svelte';
	import SettingsSwitch from '#lib/components/settings/settings-switch.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import * as ToggleGroup from '#lib/components/ui/toggle-group/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { FILTER_LABEL, NOTY_CHANNELS, NOTY_FILTER_OPTIONS, PHOTON_FILTER_OPTIONS, WRIST_FILTER_OPTIONS, type Channel, type FilterOption, type FilterValue } from '#lib/notifications/noty.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { PhotonLobby } from '#lib/photon/photon.svelte.js';
	import { notySettings } from '#lib/notifications/noty.svelte.js';
	import { accountSettings } from '#lib/settings/account-settings.svelte.js';

	// The original's FeedFiltersDialog: one Off/On/Favorites/Friends/Everyone choice per kind of
	// event, saved as it changes. The original has one column for everything that pops up (noty)
	// and one for the wrist feed; here the server keeps a column per channel, so the notification
	// dialog picks the channel it edits, the webhook among them. The alarm mode is the original's
	// third: the notification rows, in the alarm's own column, with its own title and reset.
	let { mode = $bindable('') }: { mode?: '' | 'noty' | 'wrist' | 'alarm' } = $props();

	let notyChannel = $state<Channel>('desktop');
	const channel = $derived<Channel>(mode === 'wrist' ? 'wrist' : mode === 'alarm' ? 'alarm' : notyChannel);
	const title = $derived(mode === 'wrist' ? m.dialog_shared_feed_filters_wrist() : mode === 'alarm' ? m.dialog_shared_feed_filters_alarm() : m.dialog_shared_feed_filters_notification());
	const options = $derived(mode === 'wrist' ? WRIST_FILTER_OPTIONS : NOTY_FILTER_OPTIONS);
	const filters = $derived(notySettings.settings.channels[channel] ?? {});
	// Which favorite groups Favorites means on this channel: the Social tab's, as the original has it
	// everywhere, or the channel's own. Turned on, it starts from the Social tab's.
	const ownGroups = $derived(notySettings.settings.favoriteGroups?.[channel]);
	// The Photon rows only while the PC runs the Photon logger, as the original showed them.
	const lobby = new PhotonLobby();
	$effect(() => {
		if (mode && vrchatAuth.ownerUserId) return lobby.watch(vrchatAuth.ownerUserId);
	});

	function set(key: string, value: string) {
		if (!value || !mode) return;
		notySettings.setScope(channel, key, value as FilterValue);
	}

	function reset() {
		if (mode) notySettings.resetChannel(channel);
	}
</script>

{#snippet row(setting: FilterOption)}
	<div class="mb-[5px] flex items-center">
		<span class="inline-block min-w-[190px] pr-2.5 text-right">
			{setting.name}
			{#if setting.tooltip}
				<Tooltip.Root>
					<Tooltip.Trigger class="ml-1.5 align-middle">
						{#if setting.tooltipWarning}<TriangleAlert class="inline-block size-4" />{:else}<Info class="inline-block size-4" />{/if}
					</Tooltip.Trigger>
					<Tooltip.Content side="top" class="max-w-80">{setting.tooltip}</Tooltip.Content>
				</Tooltip.Root>
			{/if}
		</span>
		<ToggleGroup.Root type="single" variant="outline" size="sm" value={filters[setting.key]} onValueChange={(v) => set(setting.key, v)}>
			{#each setting.options as option (option)}
				<ToggleGroup.Item value={option}>{FILTER_LABEL[option]}</ToggleGroup.Item>
			{/each}
		</ToggleGroup.Root>
	</div>
{/snippet}

<Dialog.Root open={!!mode} onOpenChange={(open) => !open && (mode = '')}>
	<Dialog.Content class="sm:max-w-140">
		<Dialog.Header>
			<Dialog.Title>{title}</Dialog.Title>
		</Dialog.Header>
		{#if mode === 'noty'}
			<ToggleGroup.Root type="single" variant="outline" size="sm" class="flex-wrap" aria-label={m.view_settings_notifications_channels_header()} value={notyChannel} onValueChange={(v) => v && (notyChannel = v as Channel)}>
				{#each NOTY_CHANNELS as c (c.value)}
					<ToggleGroup.Item value={c.value}>{c.label}</ToggleGroup.Item>
				{/each}
			</ToggleGroup.Root>
		{/if}
		<div class="flex flex-col gap-1 px-2">
			<SettingsSwitch
				label={m.view_settings_notifications_channel_favorite_groups()}
				description={m.view_settings_notifications_channel_favorite_groups_description()}
				checked={!!ownGroups}
				disabled={!notySettings.loaded || !accountSettings.settings}
				onchange={(on) => notySettings.setFavoriteGroups(channel, on ? [...(accountSettings.settings?.favoriteFriendGroups ?? [])] : null)}
			/>
			{#if ownGroups}
				<MultiSelect class="w-full" values={ownGroups} options={accountSettings.friendGroupOptions} placeholder={m.side_panel_settings_favorite_groups_placeholder()} disabled={!notySettings.loaded} onchange={(v) => notySettings.setFavoriteGroups(channel, v)} />
			{/if}
		</div>
		<Tooltip.Provider>
			<div class="h-[60vh] overflow-y-auto text-[15px]">
				{#each options as setting (setting.key)}
					{@render row(setting)}
				{/each}
				{#if lobby.snapshot.enabled}
					<br />
					<div class="mb-[5px] flex items-center">
						<span class="inline-block min-w-[190px] pr-2.5 text-right">{m.view_feed_photon_event_logging()}</span>
					</div>
					{#each PHOTON_FILTER_OPTIONS as setting (setting.key)}
						{@render row(setting)}
					{/each}
				{/if}
			</div>
		</Tooltip.Provider>
		<Dialog.Footer>
			<Button variant="secondary" onclick={reset}>{m.dialog_image_crop_reset()}</Button>
			<Button onclick={() => (mode = '')}>{m.dialog_change_log_close()}</Button>
		</Dialog.Footer>
	</Dialog.Content>
</Dialog.Root>
