<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { untrack } from 'svelte';
	import { toast } from 'svelte-sonner';
	import SettingsGroup from '#lib/components/settings/settings-group.svelte';
	import SettingsItem from '#lib/components/settings/settings-item.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import { Switch } from '#lib/components/ui/switch/index.js';
	import * as Select from '#lib/components/ui/select/index.js';
	import { api, ApiError } from '#lib/api/client.js';
	import { ownPath, vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { formatDate } from '#lib/helpers/format.js';
	import {
		WEBHOOK_FORMATS,
		webhookDeliveryText,
		webhookFormatLabel,
		webhookSaveBody,
		webhookUrlChanged,
		type AccountWebhook,
		type WebhookDeliveryStatus
	} from '#lib/settings/session-webhook.js';

	// This browser's account's webhook: where the server reports a lost session with no tab open.
	// The original has no such thing; see lib/settings/session-webhook.ts. `onsent` lets the page
	// refresh the account list, which shows the last message too.
	let { onsent }: { onsent?: () => void } = $props();

	let webhook = $state<AccountWebhook | null>(null);
	let urlDraft = $state('');
	let error = $state('');
	let saving = $state(false);
	let testing = $state(false);
	let testResult = $state<WebhookDeliveryStatus | null>(null);

	async function load() {
		webhook = null;
		testResult = null;
		if (!vrchatAuth.ownerUserId) return;
		try {
			webhook = await api.get<AccountWebhook>(ownPath('/webhook'));
			urlDraft = webhook.url;
			error = '';
		} catch (err) {
			error = ApiError.from(err).message;
		}
	}

	async function save(change: { enabled?: boolean; format?: string; urlDraft?: string; sessionAlerts?: boolean; feedNotifications?: boolean }) {
		if (!webhook || saving) return;
		saving = true;
		try {
			const removing = change.urlDraft !== undefined && change.urlDraft.trim() === '';
			webhook = await api.put<AccountWebhook>(ownPath('/webhook'), webhookSaveBody(webhook, change));
			urlDraft = webhook.url;
			error = '';
			if (change.urlDraft !== undefined) toast.success(removing ? m.view_settings_session_webhook_removed() : m.view_settings_session_webhook_saved());
		} catch (err) {
			// The server says why it will not post to an address; shown under the field.
			error = ApiError.from(err).message;
		} finally {
			saving = false;
		}
	}

	async function sendTest() {
		if (!webhook || testing) return;
		testing = true;
		testResult = null;
		try {
			testResult = await api.post<WebhookDeliveryStatus>(ownPath('/webhook/test'));
			webhook = { ...webhook, lastDelivery: testResult };
			error = '';
			onsent?.();
		} catch (err) {
			error = ApiError.from(err).message;
		} finally {
			testing = false;
		}
	}

	$effect(() => {
		void vrchatAuth.ownerUserId;
		untrack(() => load());
	});
</script>

<SettingsGroup title={m.view_settings_session_webhook_header()}>
	{#snippet description()}{m.view_settings_session_webhook_description()}{/snippet}
	{#if webhook}
		<SettingsItem label={m.view_settings_session_webhook_enable()} description={m.view_settings_session_webhook_enable_description()} toggle>
			<Switch checked={webhook.enabled} disabled={saving} aria-label={m.view_settings_session_webhook_enable()} onCheckedChange={(v) => save({ enabled: v })} />
		</SettingsItem>
		<SettingsItem label={m.view_settings_session_webhook_session_alerts()} description={m.view_settings_session_webhook_session_alerts_description()} toggle>
			<Switch checked={webhook.sessionAlerts} disabled={saving} aria-label={m.view_settings_session_webhook_session_alerts()} onCheckedChange={(v) => save({ sessionAlerts: v })} />
		</SettingsItem>
		<SettingsItem label={m.view_settings_session_webhook_feed_notifications()} description={m.view_settings_session_webhook_feed_notifications_description()} toggle>
			<Switch checked={webhook.feedNotifications} disabled={saving} aria-label={m.view_settings_session_webhook_feed_notifications()} onCheckedChange={(v) => save({ feedNotifications: v })} />
		</SettingsItem>
		<SettingsItem label={m.view_settings_session_webhook_format()} description={m.view_settings_session_webhook_format_description()}>
			<Select.Root type="single" value={webhook.format} onValueChange={(v) => save({ format: v })}>
				<Select.Trigger size="sm" class="w-36">{webhookFormatLabel(webhook.format)}</Select.Trigger>
				<Select.Content>
					{#each WEBHOOK_FORMATS as format (format)}<Select.Item value={format} label={webhookFormatLabel(format)} />{/each}
				</Select.Content>
			</Select.Root>
		</SettingsItem>
		<SettingsItem label={m.view_settings_session_webhook_url()} description={m.view_settings_session_webhook_url_description()}>
			<Input
				type="text"
				class="h-8 w-64"
				maxlength={2048}
				autocomplete="off"
				spellcheck={false}
				bind:value={urlDraft}
				placeholder={m.view_settings_session_webhook_url_placeholder()}
				aria-label={m.view_settings_session_webhook_url()}
				onkeydown={(e) => e.key === 'Enter' && webhook && webhookUrlChanged(webhook, urlDraft) && save({ urlDraft })}
			/>
			<Button size="sm" variant="outline" disabled={saving || !webhookUrlChanged(webhook, urlDraft)} onclick={() => save({ urlDraft })}>
				{m.view_settings_session_webhook_save()}
			</Button>
		</SettingsItem>
		<SettingsItem label={m.view_settings_session_webhook_test()} description={m.view_settings_session_webhook_test_description()}>
			<Button size="sm" variant="outline" disabled={testing || !webhook.configured} onclick={sendTest}>
				{testing ? m.view_settings_session_webhook_testing() : m.view_settings_session_webhook_test()}
			</Button>
		</SettingsItem>
		{#if testResult}
			<p class="text-sm {testResult.delivered ? 'text-muted-foreground' : 'text-destructive'}" role="status">
				{testResult.delivered
					? m.view_settings_session_webhook_test_delivered({ result: testResult.result })
					: m.view_settings_session_webhook_test_failed({ result: testResult.result })}
			</p>
		{:else if webhook.lastDelivery}
			<p class="text-xs {webhook.lastDelivery.delivered ? 'text-muted-foreground' : 'text-destructive'}">
				{webhookDeliveryText(webhook.lastDelivery, formatDate)}
			</p>
		{/if}
	{/if}
	{#if error}
		<p class="text-sm text-destructive" role="alert">{error}</p>
	{/if}
</SettingsGroup>
