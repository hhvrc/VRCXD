<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { copyText } from '#lib/helpers/feedback.js';
	import SettingsGroup from '#lib/components/settings/settings-group.svelte';
	import SettingsItem from '#lib/components/settings/settings-item.svelte';
	import { Button } from '#lib/components/ui/button/index.js';

	// The web client can request the local editor, but the link never carries settings or consent.
	const owner = $derived(vrchatAuth.ownerUserId);
</script>

<div class="flex flex-col gap-6">
	<SettingsGroup title={m.voice_control_title()}>
		{#snippet description()}{m.voice_control_note()}{/snippet}
		{#if owner}
			{@const id = owner}
			<SettingsItem label={m.voice_control_id()} description={id}>
				<Button size="sm" variant="outline" onclick={() => copyText(id, m.voice_control_copied())}>{m.voice_control_copy()}</Button>
			</SettingsItem>
		{/if}
		<div class="flex flex-wrap items-center gap-3 py-2">
			<Button size="sm" href="vrcx://voice-settings">{m.voice_control_open()}</Button>
			<p class="min-w-48 flex-1 text-xs text-muted-foreground">{m.voice_control_hint()}</p>
		</div>
	</SettingsGroup>
	<SettingsGroup title={m.voice_control_setup()}>
		<SettingsItem label={m.voice_control_worker()} description={m.voice_control_worker_help()}><span aria-hidden="true">1</span></SettingsItem>
		<SettingsItem label={m.voice_control_commands()} description={m.voice_control_commands_help()}><span aria-hidden="true">2</span></SettingsItem>
		<SettingsItem label={m.voice_control_mic()} description={m.voice_control_mic_help()}><span aria-hidden="true">3</span></SettingsItem>
		<p class="mt-2 border-t pt-3 text-xs text-muted-foreground">{m.voice_control_privacy()}</p>
	</SettingsGroup>
</div>
