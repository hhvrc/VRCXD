<script lang="ts">
	import { onMount } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { m } from '#lib/paraglide/messages.js';
	import { copyText } from '#lib/helpers/feedback.js';
	import { formatDate } from '#lib/helpers/format.js';
	import { SMALL_DIALOG } from '#lib/styles.js';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import SettingsGroup from './settings-group.svelte';
	import SettingsItem from './settings-item.svelte';
	import SettingsSelect from './settings-select.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import {
		MCP_DEFAULT_EXPIRY_DAYS, MCP_EXPIRY_DAYS, MCP_TOKEN_NAME_MAX, McpCredentials, mcpEndpoint, mcpTokenExpired, sendsInTheClear, type McpToken
	} from '#lib/settings/mcp-credentials.svelte.js';

	// The parent keys this by account, so one account's credentials and secret never show under another.
	let { owner }: { owner: string } = $props();
	// svelte-ignore state_referenced_locally
	const credentials = new McpCredentials(owner);
	const expiryOptions = MCP_EXPIRY_DAYS.map((days) => ({ value: String(days), get label() { return m.mcp_credentials_days({ days }); } }));

	/** The form: a new credential, or with `rotating` a new secret for one there is. */
	let form = $state<{ name: string; days: string; rotating?: McpToken }>();
	let confirming = $state<Confirming>();
	let endpoint = $state('');
	let inTheClear = $state(false);

	onMount(() => {
		endpoint = mcpEndpoint(location.origin);
		inTheClear = sendsInTheClear(location.origin);
		void credentials.load();
		return () => credentials.close();
	});

	const add = (name: string) => (form = { name, days: String(MCP_DEFAULT_EXPIRY_DAYS) });
	const rotate = (token: McpToken) => (form = { name: token.name, days: String(MCP_DEFAULT_EXPIRY_DAYS), rotating: token });

	async function submit(event: SubmitEvent) {
		event.preventDefault();
		if (!form?.name.trim()) return;
		const { name, days, rotating } = form;
		const done = rotating ? await credentials.rotate(rotating, Number(days)) : await credentials.create(name, Number(days));
		// A credential revoked elsewhere has nothing left to rotate.
		if (done || (rotating && !credentials.tokens.some((t) => t.id === rotating.id))) form = undefined;
	}

	function revoke(token: McpToken) {
		confirming = {
			description: m.mcp_credentials_revoke_confirm({ name: token.name }),
			confirmText: m.mcp_credentials_revoke(),
			destructive: true,
			run: async () => {
				confirming = undefined;
				if (await credentials.revoke(token)) toast.success(m.mcp_credentials_revoked({ name: token.name }));
			}
		};
	}
</script>

<SettingsGroup title={m.mcp_credentials_title()}>
	{#snippet description()}{m.mcp_credentials_description()}{/snippet}
	<SettingsItem label={m.mcp_credentials_endpoint()} description={endpoint}>
		<Button size="sm" variant="outline" disabled={!endpoint} onclick={() => copyText(endpoint, m.mcp_credentials_endpoint_copied())}>{m.mcp_credentials_endpoint_copy()}</Button>
	</SettingsItem>
	<p class="text-xs text-muted-foreground">{m.mcp_credentials_endpoint_help()}</p>
	{#if inTheClear}<p class="text-xs text-destructive">{m.mcp_credentials_insecure()}</p>{/if}
	{#if credentials.loaded}
		{#if !credentials.enabled}<p class="text-xs text-destructive">{m.mcp_credentials_disabled({ variable: 'VRCX__MCP__ENABLED=true' })}</p>{/if}
		<ul class="m-0 list-none p-0" aria-label={m.mcp_credentials_title()}>
			{#each credentials.tokens as token (token.id)}
				<li class="flex flex-wrap items-center justify-between gap-3 border-b py-3">
					<div class="min-w-0 space-y-1 text-xs text-muted-foreground">
						<strong class="text-sm break-all text-foreground">{token.name}</strong>
						<p>{m.mcp_credentials_created({ at: formatDate(token.createdAt) })}</p>
						{#if mcpTokenExpired(token)}
							<p class="text-destructive">{m.mcp_credentials_expired({ at: formatDate(token.expiresAt) })}</p>
						{:else}
							<p>{m.mcp_credentials_expires({ at: formatDate(token.expiresAt) })}</p>
						{/if}
					</div>
					<div class="flex flex-wrap gap-2">
						<Button size="sm" variant="outline" disabled={credentials.busy} aria-label={m.mcp_credentials_rotate_named({ name: token.name })} onclick={() => rotate(token)}>{m.mcp_credentials_rotate()}</Button>
						<Button size="sm" variant="ghost" class="text-destructive" disabled={credentials.busy} aria-label={m.mcp_credentials_revoke_named({ name: token.name })} onclick={() => revoke(token)}>{m.mcp_credentials_revoke()}</Button>
					</div>
				</li>
			{:else}
				<li class="py-2 text-sm text-muted-foreground">{m.mcp_credentials_empty()}</li>
			{/each}
		</ul>
		{#if form}
			<form onsubmit={submit}>
				<fieldset disabled={credentials.busy} class="min-w-0">
					{#if form.rotating}
						<p class="py-2 text-sm">{m.mcp_credentials_rotate_help({ name: form.rotating.name })}</p>
					{:else}
						<SettingsItem label={m.mcp_credentials_name()} description={m.mcp_credentials_name_help()}>
							<Input class="h-8 w-60 max-w-full" maxlength={MCP_TOKEN_NAME_MAX} autocomplete="off" bind:value={form.name} aria-label={m.mcp_credentials_name()} />
						</SettingsItem>
					{/if}
					<SettingsSelect label={m.mcp_credentials_expiry()} options={expiryOptions} value={form.days} disabled={credentials.busy} onchange={(days) => { if (form) form.days = days; }} />
					<div class="mt-2 flex justify-end gap-2">
						<Button size="sm" variant="outline" onclick={() => (form = undefined)}>{m.common_actions_cancel()}</Button>
						<Button size="sm" type="submit" disabled={!form.name.trim()}>{form.rotating ? m.mcp_credentials_rotate_submit() : m.mcp_credentials_create()}</Button>
					</div>
				</fieldset>
			</form>
		{:else}
			<div class="mt-3 flex flex-wrap gap-2">
				<Button size="sm" variant="outline" disabled={credentials.busy} onclick={() => add(m.mcp_credentials_hermes_name())}>{m.mcp_credentials_add_hermes()}</Button>
				<Button size="sm" variant="outline" disabled={credentials.busy} onclick={() => add(m.mcp_credentials_voice_name())}>{m.mcp_credentials_add_voice()}</Button>
			</div>
		{/if}
	{/if}
	{#if credentials.error}
		<div class="flex flex-wrap items-center gap-2">
			<p class="text-sm text-destructive" role="alert">{credentials.error}</p>
			{#if !credentials.loaded}<Button size="sm" variant="outline" onclick={() => credentials.load()}>{m.common_actions_refresh()}</Button>{/if}
		</div>
	{/if}
</SettingsGroup>

<ActionDialogs bind:confirming />

<!-- The secret cannot be shown again, so only Done closes this, not a stray click or Escape. -->
<Dialog.Root bind:open={() => !!credentials.issued, (open) => { if (!open) credentials.dismiss(); }}>
	<Dialog.Content class={SMALL_DIALOG} showCloseButton={false} interactOutsideBehavior="ignore" escapeKeydownBehavior="ignore">
		{#if credentials.issued}
			{@const { token, secret } = credentials.issued}
			<Dialog.Header>
				<Dialog.Title>{m.mcp_credentials_secret_title({ name: token.name })}</Dialog.Title>
				<Dialog.Description>{m.mcp_credentials_secret_help()}</Dialog.Description>
			</Dialog.Header>
			<code class="rounded-md border bg-muted p-3 text-xs break-all select-all">{secret}</code>
			<p class="text-xs text-muted-foreground">{m.mcp_credentials_secret_header()}</p>
			<Dialog.Footer>
				<Button variant="outline" onclick={() => copyText(secret, m.mcp_credentials_secret_copied())}>{m.mcp_credentials_secret_copy()}</Button>
				<Button onclick={() => credentials.dismiss()}>{m.mcp_credentials_secret_done()}</Button>
			</Dialog.Footer>
		{/if}
	</Dialog.Content>
</Dialog.Root>
