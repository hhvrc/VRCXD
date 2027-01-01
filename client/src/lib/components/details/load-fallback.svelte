<script lang="ts">
	import CopyId from '#lib/components/common/copy-id.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Spinner } from '#lib/components/ui/spinner/index.js';

	// What a pop-up shows before its user, world, avatar or group has loaded: a spinner, or why it
	// could not load with the id to copy and a refresh to try again.
	let { error, id, refreshing, label, onrefresh }: { error: string; id: string; refreshing: boolean; label: string; onrefresh: () => void } = $props();
</script>

{#if error}
	<div class="flex flex-col items-start gap-2 p-1.5">
		<p class="text-sm text-destructive">{error}</p>
		<CopyId {id} />
		<Button variant="outline" size="sm" disabled={refreshing} onclick={onrefresh}>{label}</Button>
	</div>
{:else}
	<div class="flex h-40 items-center justify-center"><Spinner /></div>
{/if}
