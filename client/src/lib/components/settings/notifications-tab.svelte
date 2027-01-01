<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import Play from '@lucide/svelte/icons/play';
	import Square from '@lucide/svelte/icons/square';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import FeedFiltersDialog from '#lib/components/settings/feed-filters-dialog.svelte';
	import SettingsGroup from '#lib/components/settings/settings-group.svelte';
	import { Input } from '#lib/components/ui/input/index.js';
	import SettingsItem from '#lib/components/settings/settings-item.svelte';
	import SettingsSelect from '#lib/components/settings/settings-select.svelte';
	import SettingsSwitch from '#lib/components/settings/settings-switch.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Select from '#lib/components/ui/select/index.js';
	import { Slider } from '#lib/components/ui/slider/index.js';
	import { Textarea } from '#lib/components/ui/textarea/index.js';
	import { storeCheckSettings } from '#lib/content/store-checks.svelte.js';
	import { formatDate } from '#lib/helpers/format.js';
	import { ALARM_SOUND_ACCEPT } from '#lib/notifications/alarm-sound.js';
	import MultiSelect from '#lib/components/common/multi-select.svelte';
	import { watchOptions, replaceWatches } from '#lib/notifications/speech-watches.js';
	import { NOTY_FILTER_OPTIONS, DESKTOP_CONDITIONS, DO_NOT_DISTURB_DURATIONS, doNotDisturbChoice, TTS_CONDITIONS, type DoNotDisturbDuration } from '#lib/notifications/noty.js';
	import { notySettings, testNotification } from '#lib/notifications/noty.svelte.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';

	let confirming = $state<Confirming>();
	function askTest() {
		return testNotification((destinations, send) => {
			confirming = {
				title: m.view_settings_notifications_notifications_test_notification(),
				description: m.view_settings_session_webhook_confirm_test({ destinations: destinations.join(', ') }),
				confirmText: m.view_settings_session_webhook_test(),
				run: () => {
					confirming = undefined;
					return send();
				}
			};
		});
	}

	// The settings page's Notifications tab: the filters dialog, the alarm, Do Not Disturb, the
	// browser's and the PC's toasts, text-to-speech with its test line, and the store checks.
	let feedFiltersMode = $state<'' | 'noty' | 'wrist' | 'alarm'>('');
	let alarmSoundInput = $state<HTMLInputElement>();
	// The original shows the path's file name, or "Default chime". The file is kept in the browser
	// it was chosen in, so the name also says whether this is that browser.
	const alarmSoundLabel = $derived.by(() => {
		const name = notySettings.settings.notificationAlarmSound;
		if (!name) return m.view_settings_notifications_notifications_notification_alarm_sound_default();
		return notySettings.alarmSoundKept === name
			? m.view_settings_notifications_notifications_notification_alarm_sound_kept({ name })
			: m.view_settings_notifications_notifications_notification_alarm_sound_missing({ name });
	});

	function pickAlarmSound(event: Event & { currentTarget: HTMLInputElement }) {
		const input = event.currentTarget;
		const file = input.files?.[0];
		// Emptied so choosing the same file again is a change too.
		input.value = '';
		if (file) void notySettings.chooseAlarmSound(file);
	}

	const watches = $derived(notySettings.settings.speechWatches ?? []);
	const people = $derived(watchOptions(sidebarData.friends, watches, m.speech_watches_missing()));
	const events = NOTY_FILTER_OPTIONS.filter((o) => ['Online', 'Offline', 'GPS', 'OnPlayerJoined', 'OnPlayerLeft', 'invite'].includes(o.key));
	const hours = Array.from({ length: 24 }, (_, i) => String(i).padStart(2, '0') + ':00');
	let ttsTestVisible = $state(false);
	let ttsTest = $state('');
	let notificationPermission = $state(typeof Notification === 'undefined' ? 'default' : Notification.permission);
	const readPermission = () => {
		if (typeof Notification !== 'undefined') notificationPermission = Notification.permission;
	};
	const conditionLabel = (value: string) => DESKTOP_CONDITIONS.find((c) => c.value === value)?.label ?? value;
	// Do Not Disturb as the server has it: one of the choices, or on for a time that is running.
	const dndChoice = $derived(notySettings.view ? doNotDisturbChoice(notySettings.view) : 'off');
	const dndLabel = $derived(
		dndChoice === 'timed'
			? m.view_settings_notifications_do_not_disturb_on_until({ at: formatDate(notySettings.settings.dnd.until ?? '') })
			: (DO_NOT_DISTURB_DURATIONS.find((d) => d.value === dndChoice)?.label ?? '')
	);
</script>

<div class="flex flex-col gap-10 py-2">
	<SettingsGroup title={m.view_settings_category_notifications()}>
		{#snippet description()}<span class={sidebarData.me?.status === 'busy' && notySettings.settings.dnd.followStatus ? 'text-destructive' : ''}>{m.view_settings_notifications_notifications_busy_warning()}</span>{/snippet}
		<SettingsItem label={m.dialog_shared_feed_filters_notification()} description={m.view_settings_notifications_notifications_notification_filter_description()}>
			<Button size="sm" variant="outline" onclick={() => (feedFiltersMode = 'noty')}>{m.dialog_shared_feed_filters_notification()}</Button>
		</SettingsItem>
		<SettingsItem label={m.view_settings_notifications_notifications_test_notification()} description={m.view_settings_notifications_test_description()}>
			<Button size="sm" variant="outline" onclick={askTest}><Play />{m.view_settings_notifications_notifications_test_notification()}</Button>
		</SettingsItem>
	</SettingsGroup>
	<SettingsGroup title={m.view_settings_notifications_do_not_disturb_header()}>
		{#snippet description()}{m.view_settings_notifications_do_not_disturb_description()}{/snippet}
		<SettingsSelect label={m.view_settings_notifications_do_not_disturb_header()} options={DO_NOT_DISTURB_DURATIONS} value={dndChoice} selected={dndLabel} disabled={!notySettings.loaded} onchange={(v) => v !== 'timed' && notySettings.setDoNotDisturb(v as DoNotDisturbDuration)} />
		<SettingsSwitch label={m.view_settings_notifications_do_not_disturb_end_on_game_start()} checked={notySettings.settings.dnd.endOnGameStart} disabled={!notySettings.loaded} onchange={(v) => notySettings.setDoNotDisturbOption('endOnGameStart', v)} />
		<SettingsSwitch label={m.view_settings_notifications_do_not_disturb_follow_status()} checked={notySettings.settings.dnd.followStatus} disabled={!notySettings.loaded} onchange={(v) => notySettings.setDoNotDisturbOption('followStatus', v)} />
	</SettingsGroup>
	<SettingsGroup title={m.view_settings_notifications_browser_header()}>
		{#snippet description()}{m.view_settings_notifications_browser_description()}{/snippet}
		{#if notificationPermission === 'denied'}<p class="text-sm text-destructive">{m.view_settings_notifications_browser_blocked()}</p>{/if}
		<SettingsSelect label={m.view_settings_notifications_notifications_desktop_notifications_when_to_display()} options={DESKTOP_CONDITIONS} value={notySettings.settings.browserToast} onchange={(v) => { notySettings.setBrowserToast(v); setTimeout(readPermission, 1500); }} />
	</SettingsGroup>
	<SettingsGroup title={m.view_settings_notifications_notifications_desktop_notifications_header()}>
		<SettingsSelect label={m.view_settings_notifications_notifications_desktop_notifications_when_to_display()} options={DESKTOP_CONDITIONS} value={notySettings.settings.desktopToast} onchange={(v) => notySettings.set('desktopToast', v)} />
		<SettingsSwitch label={m.view_settings_notifications_notifications_desktop_notifications_desktop_notification_while_afk()} checked={notySettings.settings.afkDesktopToast} onchange={(v) => notySettings.set('afkDesktopToast', v)} />
	</SettingsGroup>
	<SettingsGroup title={m.view_settings_notifications_notifications_notification_alarm()}>
		<SettingsItem label={m.view_settings_notifications_notifications_notification_alarm()} description={m.view_settings_notifications_notifications_notification_alarm_description()}>
			<Button size="sm" variant="outline" onclick={() => (feedFiltersMode = 'alarm')}>{m.view_settings_notifications_notifications_notification_alarm()}</Button>
		</SettingsItem>
		<SettingsItem label={m.view_settings_notifications_notifications_notification_alarm_sound()} description={alarmSoundLabel}>
			<!-- The original opens the PC's file dialog through its bridge; a page has the browser's own picker, and keeps the file it gives in this browser. -->
			<input bind:this={alarmSoundInput} type="file" class="hidden" accept={ALARM_SOUND_ACCEPT} onchange={pickAlarmSound} />
			<Button size="sm" variant="outline" disabled={!notySettings.loaded} onclick={() => alarmSoundInput?.click()}>{m.view_settings_notifications_notifications_notification_alarm_sound_browse()}</Button>
			{#if notySettings.settings.notificationAlarmSound}
				<Button size="sm" variant="outline" onclick={() => notySettings.clearAlarmSound()}>{m.view_settings_notifications_notifications_notification_alarm_sound_reset()}</Button>
			{/if}
			{#if notySettings.alarmPlaying}
				<Button size="sm" variant="outline" onclick={() => notySettings.stopAlarm()}><Square />{m.view_settings_notifications_notifications_notification_alarm_sound_stop()}</Button>
			{:else}
				<Button size="sm" variant="outline" onclick={() => notySettings.previewAlarm()}><Play />{m.view_settings_notifications_notifications_notification_alarm_sound_preview()}</Button>
			{/if}
		</SettingsItem>
		{#if notySettings.settings.notificationAlarmSound}
			<SettingsItem label={m.desktop_alarm()} description={m.desktop_alarm_description()}>
				<Button size="sm" variant="outline" disabled={notySettings.copyingAlarm || (!notySettings.settings.hasDesktopAlarm && notySettings.alarmSoundKept !== notySettings.settings.notificationAlarmSound)} onclick={() => notySettings.toggleDesktopSound()}>
					{notySettings.settings.hasDesktopAlarm ? m.desktop_alarm_remove() : m.desktop_alarm_copy()}
				</Button>
			</SettingsItem>
		{/if}
		<SettingsItem label={m.view_settings_notifications_notifications_notification_alarm_volume()}>
			<div class="w-75 max-w-full pt-1">
				<Slider type="single" value={notySettings.settings.notificationAlarmVolume} min={0} max={100} step={1} disabled={!notySettings.loaded} onValueChange={(v) => notySettings.hearNotificationAlarmVolume(v)} onValueCommit={(v) => notySettings.setNotificationAlarmVolume(v)} />
			</div>
		</SettingsItem>
		<SettingsSwitch label={m.view_settings_notifications_notifications_notification_alarm_repeat()} description={m.view_settings_notifications_notifications_notification_alarm_repeat_description()} checked={notySettings.settings.notificationAlarmRepeat} disabled={!notySettings.loaded} onchange={(v) => notySettings.set('notificationAlarmRepeat', v)} />
	</SettingsGroup>
	<SettingsGroup title={m.speech_watches()}>
		{#snippet description()}{m.speech_watches_note()}{/snippet}
		{#each events as event (event.key)}
			<SettingsItem label={event.key === 'OnPlayerJoined' ? m.speech_watches_join() : event.key === 'OnPlayerLeft' ? m.speech_watches_leave() : event.name}>
				<MultiSelect compact class="w-60" values={watches.filter((w) => w.kind === event.key).map((w) => w.userId)}
					options={people} placeholder={m.speech_watches_empty()} disabled={!notySettings.loaded}
					onchange={(ids) => notySettings.save((s) => ({ speechWatches: replaceWatches(s.speechWatches ?? [], event.key, ids) }))} />
			</SettingsItem>
		{/each}
		<SettingsItem label={m.speech_watches_cooldown()}>
			<Input class="w-24" type="number" min={0} max={3600} value={notySettings.settings.speechWatchCooldownSeconds ?? 60}
				disabled={!notySettings.loaded} onchange={(e) => { if (e.currentTarget.value && e.currentTarget.checkValidity()) notySettings.set('speechWatchCooldownSeconds', Number(e.currentTarget.value)); }} />
		</SettingsItem>
		<SettingsItem label={m.speech_watches_quiet()} description={m.speech_watches_hours()}>
			<div class="flex flex-wrap items-center gap-2">
				{#each ['speechWatchQuietStart', 'speechWatchQuietEnd'] as field}
					{@const key = field === 'speechWatchQuietStart' ? 'speechWatchQuietStart' : 'speechWatchQuietEnd'}
					<select class="rounded-md border bg-background p-2" aria-label={key === 'speechWatchQuietStart' ? m.speech_watches_start() : m.speech_watches_end()}
						disabled={!notySettings.loaded} value={notySettings.settings[key] ?? 0}
						onchange={(e) => notySettings.save({ [key]: Number(e.currentTarget.value), speechWatchTimeZone: Intl.DateTimeFormat().resolvedOptions().timeZone })}>
						{#each hours as hour, i}<option value={i}>{hour}</option>{/each}
					</select>
				{/each}
				<span class="text-xs text-muted-foreground">{notySettings.settings.speechWatchTimeZone ?? 'UTC'}</span>
			</div>
		</SettingsItem>
	</SettingsGroup>
	<SettingsGroup title={m.view_settings_notifications_notifications_text_to_speech_header()}>
		{#snippet description()}{m.notification_speech_delivery()}{/snippet}
		<SettingsSelect label={m.view_settings_notifications_notifications_text_to_speech_when_to_play()} options={TTS_CONDITIONS} value={notySettings.settings.notificationTts} selected={conditionLabel(notySettings.settings.notificationTts)} onchange={(v) => notySettings.setNotificationTTS(v)} />
		<SettingsItem label={m.view_settings_notifications_notifications_text_to_speech_tts_voice()}>
			<Select.Root type="single" value={String(notySettings.ttsVoice)} disabled={notySettings.settings.notificationTts === 'Never'} onValueChange={(v) => notySettings.setVoice(Number(v))}>
				<Select.Trigger size="sm" class="max-w-64"><span class="truncate">{notySettings.voices[notySettings.ttsVoice]?.name ?? notySettings.voices[0]?.name ?? ''}</span></Select.Trigger>
				<Select.Content>
					{#each notySettings.voices as voice, i (i)}<Select.Item value={String(i)} label={voice.name} />{/each}
				</Select.Content>
			</Select.Root>
		</SettingsItem>
		<SettingsItem label={m.desktop_voice()} description={m.desktop_voice_description()}>
			<Input class="max-w-64" maxlength={256} value={notySettings.settings.desktopVoice ?? ''} disabled={!notySettings.loaded} onchange={(event) => notySettings.set('desktopVoice', event.currentTarget.value.trim())} />
		</SettingsItem>
		<SettingsSwitch label={m.view_settings_notifications_notifications_text_to_speech_use_memo_nicknames()} checked={notySettings.settings.notificationTtsNickName} disabled={notySettings.settings.notificationTts === 'Never'} onchange={(v) => notySettings.set('notificationTtsNickName', v)} />
		<SettingsSwitch label={m.view_settings_notifications_notifications_text_to_speech_tts_test_placeholder()} checked={ttsTestVisible} onchange={(v) => (ttsTestVisible = v)} />
		{#if ttsTestVisible}
			<div class="mt-1 flex items-center gap-2">
				<Textarea bind:value={ttsTest} placeholder={m.view_settings_notifications_notifications_text_to_speech_tts_test_placeholder()} rows={1} class="min-h-0 w-44 resize-none" />
				<Button size="sm" variant="outline" onclick={() => { speechSynthesis.cancel(); notySettings.speak(ttsTest); }}>{m.view_settings_notifications_notifications_text_to_speech_play()}</Button>
			</div>
		{/if}
	</SettingsGroup>
	<SettingsGroup title={m.view_settings_notifications_notifications_inventory_notifications_header()}>
		<SettingsSwitch label={m.view_settings_notifications_notifications_inventory_notifications_inventory_bundle_notifications()} description={m.view_settings_notifications_notifications_inventory_notifications_inventory_bundle_notifications_description()} checked={storeCheckSettings.inventoryBundles.value} onchange={(v) => (storeCheckSettings.inventoryBundles.value = v)} />
		<SettingsSwitch label={m.dialog_free_store_item_dialog_header()} description={m.view_settings_notifications_notifications_inventory_notifications_free_store_item_notifications_description()} checked={storeCheckSettings.freeStoreItems.value} onchange={(v) => (storeCheckSettings.freeStoreItems.value = v)} />
	</SettingsGroup>
</div>

<FeedFiltersDialog bind:mode={feedFiltersMode} />

<ActionDialogs bind:confirming />
