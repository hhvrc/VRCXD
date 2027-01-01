<script lang="ts">
	import { onMount } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { m } from '#lib/paraglide/messages.js';
	import { ApiError } from '#lib/api/client.js';
	import { formatDate } from '#lib/helpers/format.js';
	import ActionDialogs, { type Confirming } from '#lib/components/dialogs/action-dialogs.svelte';
	import SettingsGroup from './settings-group.svelte';
	import SettingsItem from './settings-item.svelte';
	import SettingsSwitch from './settings-switch.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import * as Select from '#lib/components/ui/select/index.js';
	import { NOTY_FILTER_OPTIONS } from '#lib/notifications/noty.js';
	import { webhookApi } from '#lib/settings/webhook-api.js';
	import {
		WEBHOOK_FORMATS, destinationSummary, newDestination, webhookDeliveryText, webhookFormatLabel, type Destination
	} from '#lib/settings/session-webhook.js';

	// The parent keys this editor by account so a late response cannot populate another account's form.
	let { owner, onsent }: { owner: string; onsent: () => void } = $props();
	const hooks = $derived(webhookApi(owner));
	let rows = $state<Destination[]>([]);
	let saved = $state(newDestination());
	let draft = $state(newDestination());
	let editing = $state(false);
	let busy = $state(false);
	let loaded = $state(false);
	let error = $state('');
	let confirming = $state<Confirming>();

	async function request(action: () => Promise<void>) {
		if (busy) return;
		busy = true;
		error = '';
		try {
			await action();
		} catch (err) {
			error = ApiError.from(err).message;
		} finally {
			busy = false;
		}
	}

	onMount(() => {
		void request(async () => {
			rows = await hooks.list();
			loaded = true;
		});
	});

	function edit(row: Destination) {
		saved = row;
		draft = { ...row, eventKinds: row.eventKinds?.slice() ?? null };
		editing = true;
		error = '';
	}

	function close() {
		draft = newDestination();
		editing = false;
		error = '';
	}

	function save() {
		return request(async () => {
			const result = await hooks.save(saved, draft);
			rows = saved.id ? rows.map((row) => row.id === saved.id ? result : row) : [...rows, result];
			close();
			toast.success(m.view_settings_session_webhook_saved());
			onsent();
		});
	}

	function remove(row: Destination) {
		confirming = {
			description: m.view_settings_session_webhook_remove_confirm({ name: row.name, address: row.url }),
			confirmText: m.common_actions_remove(),
			destructive: true,
			run: () => request(async () => {
				confirming = undefined;
				await hooks.remove(row.id);
				rows = rows.filter((item) => item.id !== row.id);
				toast.success(m.view_settings_session_webhook_removed());
				onsent();
			})
		};
	}

	function sendTest(row: Destination) {
		return request(async () => {
			const result = await hooks.test(row.id);
			row.lastDelivery = result;
			if (result.delivered) toast.success(m.view_settings_session_webhook_test_delivered({ result: result.result }));
			else toast.error(m.view_settings_session_webhook_test_failed({ result: result.result }));
			onsent();
		});
	}
</script>

<SettingsGroup title={m.view_settings_session_webhook_header()}>
	{#snippet description()}{m.view_settings_session_webhook_description()}{/snippet}
	{#if editing}
		<fieldset disabled={busy} class="min-w-0">
			<SettingsItem label={m.view_settings_session_webhook_name()}>
				<Input class="h-8 w-60 max-w-full" maxlength={100} bind:value={draft.name} aria-label={m.view_settings_session_webhook_name()} />
			</SettingsItem>
			<SettingsItem label={m.view_settings_session_webhook_url()} description={m.view_settings_session_webhook_url_description()}>
				<Input type={draft.url === saved.url ? 'text' : 'password'} class="h-8 w-60 max-w-full" maxlength={2048} autocomplete="off" spellcheck={false}
					bind:value={draft.url} placeholder={m.view_settings_session_webhook_url_placeholder()} aria-label={m.view_settings_session_webhook_url()} />
			</SettingsItem>
			<SettingsItem label={m.view_settings_session_webhook_format()} description={m.view_settings_session_webhook_format_description()}>
				<Select.Root type="single" value={draft.format} onValueChange={(v) => { if (v) draft.format = v; }}>
					<Select.Trigger size="sm" class="w-36">{webhookFormatLabel(draft.format)}</Select.Trigger>
					<Select.Content>
						{#each WEBHOOK_FORMATS as format (format)}<Select.Item value={format} label={webhookFormatLabel(format)} />{/each}
					</Select.Content>
				</Select.Root>
			</SettingsItem>
			<SettingsSwitch label={m.view_settings_session_webhook_session_alerts()} description={m.view_settings_session_webhook_session_alerts_description()} checked={draft.sessionAlerts} onchange={(v) => draft.sessionAlerts = v} />
			<SettingsSwitch label={m.view_settings_session_webhook_feed_notifications()} description={m.view_settings_session_webhook_feed_notifications_description()} checked={draft.feedNotifications} onchange={(v) => draft.feedNotifications = v} />
			{#if draft.feedNotifications}
				<SettingsSwitch label={m.view_settings_session_webhook_limit()} description={m.view_settings_session_webhook_limit_help()} checked={draft.eventKinds != null} onchange={(v) => draft.eventKinds = v ? [] : null} />
				{#if draft.eventKinds}
					<div class="grid max-h-60 grid-cols-1 gap-2 overflow-y-auto rounded-md border p-3 sm:grid-cols-2">
						{#each NOTY_FILTER_OPTIONS as option (option.key)}
							<label class="flex items-center gap-2 text-sm">
								<input type="checkbox" value={option.key} bind:group={draft.eventKinds} /> {option.name}
							</label>
						{/each}
					</div>
				{/if}
			{/if}
			<SettingsSwitch label={m.view_settings_session_webhook_enable()} description={destinationSummary(draft)} checked={draft.enabled} onchange={(v) => draft.enabled = v} />
			<div class="mt-2 flex justify-end gap-2">
				<Button size="sm" variant="outline" onclick={close}>{m.common_actions_cancel()}</Button>
				<Button size="sm" disabled={!draft.name.trim() || !draft.url.trim() || busy} onclick={save}>{m.view_settings_session_webhook_save()}</Button>
			</div>
		</fieldset>
	{:else if loaded}
		{#each rows as row (row.id)}
			<div class="flex flex-wrap items-center justify-between gap-3 border-b py-3">
				<div class="min-w-0 space-y-1 text-xs text-muted-foreground">
					<div class="flex flex-wrap items-center gap-2">
						<strong class="text-sm break-all text-foreground">{row.name}</strong>
						<span class="rounded-md border px-1.5 py-0.5">{row.enabled ? m.view_settings_session_webhook_enabled() : m.view_settings_session_webhook_disabled()}</span>
						{#if row.legacy}<span>{m.view_settings_session_webhook_legacy()}</span>{/if}
					</div>
					<p class="break-all">{webhookFormatLabel(row.format)} · {row.url}</p>
					<p>{destinationSummary(row)}</p>
					{#if row.lastDelivery}
						<p role="status" class:text-destructive={!row.lastDelivery.delivered}>{webhookDeliveryText(row.lastDelivery, formatDate)}</p>
					{/if}
				</div>
				<div class="flex flex-wrap gap-2">
					<Button size="sm" variant="outline" disabled={busy} onclick={() => edit(row)}>{m.view_settings_session_webhook_edit()}</Button>
					<Button size="sm" variant="outline" disabled={busy || !row.configured} onclick={() => sendTest(row)}>{m.view_settings_session_webhook_test()}</Button>
					<Button size="sm" variant="ghost" class="text-destructive" disabled={busy} onclick={() => remove(row)}>{m.common_actions_remove()}</Button>
				</div>
			</div>
		{:else}
			<p class="text-sm text-muted-foreground">{m.view_settings_session_webhook_empty()}</p>
		{/each}
		<Button class="mt-3 self-start" size="sm" variant="outline" disabled={busy} onclick={() => edit(newDestination())}>{m.view_settings_session_webhook_add()}</Button>
	{/if}
	{#if error}<p class="text-sm text-destructive" role="alert">{error}</p>{/if}
</SettingsGroup>
<ActionDialogs bind:confirming />
