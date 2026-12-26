<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { avatarHref } from '#lib/api/links.js';
	import { parseAvatarId, safeAvatar } from '#lib/avatars/safe-avatar.svelte.js';
	import SettingsGroup from '#lib/components/settings/settings-group.svelte';
	import SettingsItem from '#lib/components/settings/settings-item.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Input } from '#lib/components/ui/input/index.js';

	// The account's safe avatar: which one it is, a pasted id to set or replace it, and Clear. The
	// avatar's name is not looked up, so that showing the settings asks nothing of VRChat.
	let { current }: { current: string | null } = $props();

	let draft = $state('');
	const invalid = $derived(!!draft.trim() && !parseAvatarId(draft));

	async function save() {
		if (!parseAvatarId(draft)) return;
		const submitted = draft;
		if (await safeAvatar.change(submitted) && draft === submitted) draft = '';
	}
</script>

<SettingsGroup title={m.safe_avatar_header()}>
	{#snippet description()}
		<p>{m.safe_avatar_description()}</p>
		<p class="mt-1">{m.safe_avatar_requirements()}</p>
	{/snippet}
	<div class="flex flex-wrap items-center justify-between gap-2 py-2" data-slot="safe-avatar-current">
		<div class="flex min-w-0 flex-col gap-0.5">
			<span class="text-sm">{m.safe_avatar_current()}</span>
			{#if current}
				<a class="font-mono text-xs break-all text-muted-foreground hover:underline" href={avatarHref(current)}>{current}</a>
			{:else}
				<span class="text-xs text-muted-foreground">{m.safe_avatar_none()}</span>
			{/if}
		</div>
		{#if current}
			<Button size="sm" variant="outline" aria-label={m.safe_avatar_clear()} disabled={safeAvatar.busy} onclick={() => safeAvatar.change(null)}>{m.common_actions_clear()}</Button>
		{/if}
	</div>
	<SettingsItem label={m.safe_avatar_id()} description={m.safe_avatar_id_hint()}>
		<Input class="h-8 w-56 font-mono text-xs" aria-label={m.safe_avatar_id()} aria-invalid={invalid} aria-describedby={invalid ? 'safe-avatar-invalid' : undefined} placeholder="avtr_xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx" autocomplete="off" spellcheck={false} bind:value={draft} onkeydown={(e) => e.key === 'Enter' && save()} />
		<Button size="sm" variant="outline" disabled={safeAvatar.busy || !parseAvatarId(draft)} onclick={save}>{current ? m.safe_avatar_replace_button() : m.safe_avatar_set_button()}</Button>
	</SettingsItem>
	{#if invalid}
		<p id="safe-avatar-invalid" class="text-xs text-destructive">{m.safe_avatar_id_invalid()}</p>
	{/if}
</SettingsGroup>
