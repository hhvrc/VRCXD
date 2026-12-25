<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { SUBTEXT_MUTED } from '#lib/details.js';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import SettingsGroup from '#lib/components/settings/settings-group.svelte';
	import SettingsItem from '#lib/components/settings/settings-item.svelte';
	import SettingsSwitch from '#lib/components/settings/settings-switch.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { cropAllPrints, deleteAllScreenshotMetadata, openFolder, pickPath } from '#lib/agent/agent.js';
	import type { AccountSettings } from '#lib/api/types.js';
	import { runBatch, toastError } from '#lib/helpers/feedback.js';
	import { agentCan } from '#lib/agent/desktop.svelte.js';
	import { accountSettings } from '#lib/settings/account-settings.svelte.js';

	// The settings page's Media tab: the screenshot helper, prints, stickers, emoji and the
	// user generated content folder.
	const settings = $derived(accountSettings.settings);
	const saveSettings = (patch: Partial<AccountSettings>) => accountSettings.save(patch);
	let confirming = $state<Confirming | undefined>();

	// The original's askDeleteAllScreenshotMetadata: asked twice, then done on the PC.
	function askDeleteAllScreenshotMetadata() {
		confirming = {
			description: m.view_settings_advanced_advanced_delete_all_screenshot_metadata_ask(),
			confirmText: m.view_settings_advanced_advanced_delete_all_screenshot_metadata_confirm_yes(),
			cancelText: m.view_settings_advanced_advanced_delete_all_screenshot_metadata_confirm_no(),
			run: () => {
				confirming = {
					description: m.view_settings_advanced_advanced_delete_all_screenshot_metadata_confirm(),
					confirmText: m.view_settings_advanced_advanced_save_instance_prints_to_file_crop_convert_old_confirm(),
					cancelText: m.view_settings_advanced_advanced_save_instance_prints_to_file_crop_convert_old_cancel(),
					destructive: true,
					run: async () => {
						confirming = undefined;
						await runBatch('Batch metadata removal', deleteAllScreenshotMetadata);
					}
				};
			}
		};
	}

	// The original's setCropInstancePrints and cropPrintsChanged: turning it on offers to crop the prints saved already.
	async function setCropInstancePrints(on: boolean) {
		if (!await saveSettings({ cropInstancePrints: on })) return;
		if (!on || !agentCan('save_media')) return;
		confirming = {
			title: '',
			description: m.view_settings_advanced_advanced_save_instance_prints_to_file_crop_convert_old(),
			confirmText: m.view_settings_advanced_advanced_save_instance_prints_to_file_crop_convert_old_confirm(),
			cancelText: m.view_settings_advanced_advanced_save_instance_prints_to_file_crop_convert_old_cancel(),
			run: async () => {
				confirming = undefined;
				await runBatch('Batch print cropping', cropAllPrints);
			}
		};
	}

	// The original's openUGCFolderSelector: the PC's folder picker, kept as the account's override.
	async function setUgcFolder() {
		try {
			const current = accountSettings.guard();
			const path = await pickPath('ugc_folder');
			if (path && current()) await saveSettings({ ugcFolderPath: path });
		} catch (err) {
			toastError(err);
		}
	}

	const openOnPc = (folder: Parameters<typeof openFolder>[0]) => openFolder(folder).catch(toastError);
</script>

<div class="flex flex-col gap-10 py-2">
	{#if settings}
		<SettingsGroup title={m.view_settings_advanced_advanced_screenshot_helper_header()}>
			{#snippet description()}Embed world and instance data into VRChat screenshots as PNG metadata.{/snippet}
			{#if accountSettings.error}
				<p class="text-sm text-destructive">{accountSettings.error}</p>
			{/if}
			<SettingsSwitch label={m.view_settings_advanced_advanced_screenshot_helper_enable()} description={m.view_settings_advanced_advanced_screenshot_helper_description_tooltip()} checked={settings.screenshotHelper} onchange={(v) => saveSettings({ screenshotHelper: v })} />
			<SettingsSwitch label={m.view_settings_advanced_advanced_screenshot_helper_modify_filename()} description={m.view_settings_advanced_advanced_screenshot_helper_modify_filename_tooltip()} checked={settings.screenshotHelperModifyFilename} disabled={!settings.screenshotHelper} onchange={(v) => saveSettings({ screenshotHelperModifyFilename: v })} />
			<SettingsSwitch label={m.view_settings_advanced_advanced_screenshot_helper_copy_to_clipboard()} checked={settings.screenshotHelperCopyToClipboard} onchange={(v) => saveSettings({ screenshotHelperCopyToClipboard: v })} />
			<SettingsItem label={m.view_settings_advanced_advanced_delete_all_screenshot_metadata_button()}>
				<Button size="sm" variant="outline" disabled={!agentCan('screenshots')} title={agentCan('screenshots') ? undefined : 'Needs the agent on the PC'} onclick={askDeleteAllScreenshotMetadata}>{m.view_settings_advanced_advanced_delete_all_screenshot_metadata_button()}</Button>
			</SettingsItem>
		</SettingsGroup>
		<SettingsGroup title={m.view_settings_pictures_pictures_auto_delete_old_prints()}>
			<SettingsSwitch label={m.view_settings_pictures_pictures_auto_delete_prints_from_vrc()} description="The server deletes the oldest prints that aren't favorites when the account connects and when a new print is made, keeping room for two." checked={settings.autoDeleteOldPrints} onchange={(v) => saveSettings({ autoDeleteOldPrints: v })} />
		</SettingsGroup>
		<SettingsGroup title={m.view_settings_advanced_advanced_user_generated_content_header()}>
			{#snippet description()}{m.view_settings_advanced_advanced_user_generated_content_description()}{/snippet}
			<div class="flex flex-wrap gap-2">
				<Button size="sm" variant="outline" disabled={!agentCan('folders')} onclick={() => openOnPc('ugc_photos')}>{m.view_settings_advanced_advanced_user_generated_content_folder()}</Button>
				<Button size="sm" variant="outline" disabled={!agentCan('pick_path')} onclick={setUgcFolder}>{m.view_settings_advanced_advanced_user_generated_content_set_folder()}</Button>
				{#if settings.ugcFolderPath}
					<Button size="sm" variant="outline" onclick={() => saveSettings({ ugcFolderPath: '' })}>{m.view_settings_advanced_advanced_user_generated_content_reset_override()}</Button>
				{/if}
			</div>
			{#if settings.ugcFolderPath}<p class={SUBTEXT_MUTED}>{settings.ugcFolderPath}</p>{/if}
		</SettingsGroup>
		<SettingsGroup title={m.view_settings_advanced_advanced_save_instance_prints_to_file_header()}>
			{#snippet description()}{m.view_settings_advanced_advanced_save_instance_prints_to_file_header_tooltip()}{/snippet}
			<SettingsSwitch label={m.view_settings_advanced_advanced_save_instance_prints_to_file_description()} checked={settings.saveInstancePrints} onchange={(v) => saveSettings({ saveInstancePrints: v })} />
			<SettingsSwitch label={m.view_settings_advanced_advanced_save_instance_prints_to_file_crop()} checked={settings.cropInstancePrints} onchange={setCropInstancePrints} />
		</SettingsGroup>
		<SettingsGroup title={m.view_settings_advanced_advanced_save_instance_stickers_to_file_header()}>
			<SettingsSwitch label={m.view_settings_advanced_advanced_save_instance_stickers_to_file_description()} checked={settings.saveInstanceStickers} onchange={(v) => saveSettings({ saveInstanceStickers: v })} />
		</SettingsGroup>
		<SettingsGroup title={m.view_settings_advanced_advanced_save_instance_emoji_to_file_header()}>
			{#snippet description()}{m.view_settings_advanced_advanced_save_instance_prints_to_file_header_tooltip()}{/snippet}
			<SettingsSwitch label={m.view_settings_advanced_advanced_save_instance_emoji_to_file_description()} checked={settings.saveInstanceEmoji} onchange={(v) => saveSettings({ saveInstanceEmoji: v })} />
		</SettingsGroup>
	{/if}
</div>

<ActionDialogs bind:confirming />
