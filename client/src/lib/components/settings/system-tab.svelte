<script lang="ts">
	import { untrack } from 'svelte';
	import { m } from '#lib/paraglide/messages.js';
	import { SUBTEXT_MUTED } from '#lib/details.js';
	import SettingsGroup from '#lib/components/settings/settings-group.svelte';
	import SettingsItem from '#lib/components/settings/settings-item.svelte';
	import OpenSourceNoticeDialog from '#lib/components/settings/open-source-notice-dialog.svelte';
	import SessionWebhook from '#lib/components/settings/session-webhook.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import { accountPath, api, ApiError, mediaCookie, setServerToken } from '#lib/api/client.js';
	import { live } from '#lib/api/live.svelte.js';
	import { serverAuth } from '#lib/api/server-auth.svelte.js';
	import type { Account } from '#lib/api/types.js';
	import { setOwnerUserId, switchAccount, vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { formatDate } from '#lib/helpers/format.js';
	import { sessionLostSummary, webhookDeliveryText } from '#lib/settings/session-webhook.js';

	// The settings page's System tab: the server's accounts (GET /1/accounts) with their sync state
	// and a "pull everything now" button per account, then the original's System tab (version,
	// repository, support, contributors, legal notice) and this browser's own connection.
	let ossOpen = $state(false);
	let accounts = $state<Account[]>([]);
	let loadError = $state('');
	let busy = $state('');
	let actionError = $state('');

	async function load() {
		try {
			accounts = await api.get<Account[]>('/1/accounts');
			loadError = '';
		} catch (err) {
			loadError = ApiError.from(err).message;
		}
	}

	// Read again once a login or a switch is through, or the row would still say Logged out.
	$effect(() => {
		void vrchatAuth.ownerUserId;
		void vrchatAuth.needsLogin;
		untrack(() => void load());
	});

	async function sync(account: Account) {
		busy = account.userId;
		actionError = '';
		try {
			await api.post(accountPath(account.userId, '/sync'));
			await load();
		} catch (err) {
			actionError = ApiError.from(err).message;
		} finally {
			busy = '';
		}
	}

	async function logout(account: Account) {
		busy = account.userId;
		actionError = '';
		try {
			await api.delete(accountPath(account.userId, '/session'));
			if (vrchatAuth.ownerUserId === account.userId) {
				setOwnerUserId('');
				vrchatAuth.needsLogin = true;
			}
			await load();
		} catch (err) {
			actionError = ApiError.from(err).message;
		} finally {
			busy = '';
		}
	}

	async function forgetToken() {
		await mediaCookie.clear();
		setServerToken('');
		serverAuth.needsToken = true;
	}
</script>

<div class="flex flex-col gap-10 py-2">
	<SettingsGroup title="VRChat accounts">
		{#snippet description()}
			Accounts the server is logged into. Friend lists sync every 5 minutes, everything else hourly.
		{/snippet}
		{#if loadError}
			<p class="text-sm text-destructive">{loadError}</p>
		{:else if accounts.length === 0}
			<p class="text-sm text-muted-foreground">No accounts yet. Log in from the dialog or the sidebar.</p>
		{:else}
			{#if actionError}
				<p class="text-sm text-destructive">{actionError}</p>
			{/if}
			<div class="flex flex-col gap-2">
				{#each accounts as account (account.userId)}
					<div class="flex flex-wrap items-center justify-between gap-2 rounded-md border border-border p-2">
						<div>
							<div class="flex items-center gap-2 text-sm font-medium text-foreground">
								{account.displayName}
								{#if account.userId === vrchatAuth.ownerUserId}
									<Badge variant="default">This browser</Badge>
								{:else}
									<Button variant="link" size="sm" class="h-auto p-0" onclick={() => switchAccount(account.userId)}>Use here</Button>
								{/if}
								<Badge variant={account.sessionValid ? 'outline' : 'destructive'}>
									{account.sessionValid ? 'Session OK' : account.session?.lostAt ? m.view_settings_accounts_session_lost_badge() : 'Logged out'}
								</Badge>
							</div>
							<div class="text-xs text-muted-foreground">
								Friends synced {account.lastFriendSyncAt ? formatDate(account.lastFriendSyncAt) : 'never'} · full sync
								{account.lastFullSyncAt ? formatDate(account.lastFullSyncAt) : 'never'}
							</div>
							<!-- A lost session: when, why and what the server is doing about it, then the last webhook message. -->
							{#if account.session?.lostAt}
								<div class="text-xs text-destructive">{sessionLostSummary(account.session, formatDate)}</div>
							{/if}
							{#if account.session?.failedWebhooks}
								<div class="text-xs text-destructive">{m.view_settings_session_webhook_failed_count({ count: account.session.failedWebhooks })}</div>
							{/if}
							{#if account.session?.lastWebhookDelivery}
								<div class="text-xs {account.session.lastWebhookDelivery.delivered ? 'text-muted-foreground' : 'text-destructive'}">
									{webhookDeliveryText(account.session.lastWebhookDelivery, formatDate)}
								</div>
							{/if}
						</div>
						<div class="flex gap-2">
							<Button variant="outline" size="sm" disabled={busy === account.userId || !account.sessionValid} onclick={() => sync(account)}>
								{busy === account.userId ? 'Working…' : 'Sync now'}
							</Button>
							<Button variant="ghost" size="sm" disabled={busy === account.userId || !account.sessionValid} onclick={() => logout(account)}>
								Log out
							</Button>
						</div>
					</div>
				{/each}
			</div>
		{/if}
	</SettingsGroup>
	{#if vrchatAuth.ownerUserId}
		{#key vrchatAuth.ownerUserId}
			<SessionWebhook owner={vrchatAuth.ownerUserId} onsent={load} />
		{/key}
	{/if}
	<!-- The original's System tab: General (version, repository, support), Contributors and
	     Legal Notice. Its updater and application (startup, tray, GPU, proxy) settings are the
	     desktop app's. -->
	<SettingsGroup title={m.view_settings_category_general()}>
		<div class="flex flex-col gap-0.5 px-1 py-1">
			<span class="block truncate text-sm leading-4.5 font-medium">{m.dialog_world_info_version()}</span>
			<span class={SUBTEXT_MUTED}>{live.serverVersion ? `VRCXD server ${live.serverVersion}` : 'Not connected'}</span>
		</div>
		{#each [{ get label() { return m.view_settings_general_general_repository_url(); }, url: 'https://github.com/vrcx-team/VRCX' }, { get label() { return m.view_settings_general_general_support(); }, url: 'https://vrcx.app/discord' }] as link (link.url)}
			<a class="flex flex-col gap-0.5 px-1 py-1" href={link.url} target="_blank" rel="noopener noreferrer">
				<span class="block truncate text-sm leading-4.5 font-medium">{link.label}</span>
				<span class={SUBTEXT_MUTED}>{link.url}</span>
			</a>
		{/each}
	</SettingsGroup>
	<SettingsGroup title={m.view_settings_general_contributors_header()}>
		<a href="https://github.com/vrcx-team/VRCX/graphs/contributors" target="_blank" rel="noopener noreferrer">
			<img src="https://contrib.rocks/image?repo=vrcx-team/VRCX" alt="Contributors" />
		</a>
	</SettingsGroup>
	<SettingsGroup title={m.view_settings_general_legal_notice_header()}>
		<div class="mb-2 flex flex-col gap-2 text-sm text-muted-foreground">
			<p class="m-0">
				&copy; 2019-{new Date().getFullYear()}
				<a href="https://github.com/pypy-vrc" target="_blank" rel="noopener noreferrer">pypy</a> &amp;
				<a href="https://github.com/Natsumi-sama" target="_blank" rel="noopener noreferrer">Natsumi</a> &amp;
				<a href="https://github.com/Map1en" target="_blank" rel="noopener noreferrer">Map1en</a>
			</p>
			<p class="m-0">{m.view_settings_general_legal_notice_info()}</p>
			<p class="m-0">{m.view_settings_general_legal_notice_disclaimer1()}</p>
			<p class="m-0">{m.view_settings_general_legal_notice_disclaimer2()}</p>
		</div>
		<SettingsItem label={m.dialog_open_source_header()}>
			<Button size="sm" variant="outline" onclick={() => (ossOpen = true)}>{m.dialog_open_source_header()}</Button>
		</SettingsItem>
	</SettingsGroup>
	<SettingsGroup title="This browser">
		<SettingsItem label="Live connection" description={live.connected ? `Connected to server ${live.serverVersion}` : 'Not connected'}>
			<span class="inline-block size-2 rounded-full {live.connected ? 'bg-status-online' : 'bg-status-offline'}"></span>
		</SettingsItem>
		<SettingsItem label="Server API token" description="Forget the stored token and enter a new one.">
			<Button variant="outline" size="sm" onclick={forgetToken}>{m.prompt_change_favorite_group_name_change()}</Button>
		</SettingsItem>
	</SettingsGroup>
</div>

<OpenSourceNoticeDialog bind:open={ossOpen} />
