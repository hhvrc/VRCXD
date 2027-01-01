<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import SettingsItem from '#lib/components/settings/settings-item.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { describeSlowRequest } from '#lib/api/request-timing.js';
	import { slowRequests } from '#lib/api/slow-requests.svelte.js';
</script>

<SettingsItem label={m.view_settings_advanced_slow_requests()} description={m.view_settings_advanced_slow_requests_description()}>
	<Button size="sm" variant="outline" disabled={slowRequests.items.length === 0} onclick={() => slowRequests.clear()}>{m.view_settings_advanced_slow_requests_clear()}</Button>
</SettingsItem>
{#if slowRequests.items.length === 0}
	<p class="text-sm text-muted-foreground">{m.view_settings_advanced_slow_requests_none()}</p>
{:else}
	<ul class="flex flex-col gap-1 text-sm">
		{#each slowRequests.items as entry (entry.at + entry.path)}
			<li class="flex flex-col">
				<span class="font-mono break-all">{new Date(entry.at).toLocaleTimeString()} {entry.method} {entry.path} {entry.status} · {entry.ms} ms</span>
				{#if entry.server.length}<span class="text-xs text-muted-foreground">{describeSlowRequest(entry)}</span>{/if}
			</li>
		{/each}
	</ul>
{/if}
