<script lang="ts">
	import Lock from '@lucide/svelte/icons/lock';
	import LockOpen from '@lucide/svelte/icons/lock-open';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { instanceDialogs } from '#lib/instances/instance-launch.svelte.js';
	import { instanceNameView } from '#lib/instances/instance-name.js';
	import { parseLocation } from '#lib/instances/location.js';
	import { cn } from '#lib/utils.js';

	// The original's InstanceName (upstream c81158dc): the region flag, "#name" that opens the launch
	// dialog, the access type as an outlined badge of its own, and the strict lock. The name carries
	// an open lock when the instance is the account's own or the one the world page was opened with.
	let {
		location,
		shortName = '',
		worldDialogShortName = '',
		currentUserId = '',
		displayName = '',
		bold = false,
		class: className = ''
	}: {
		location: string;
		shortName?: string | null;
		worldDialogShortName?: string | null;
		currentUserId?: string | null;
		/** The instance's own display name, when VRChat gave one. */
		displayName?: string | null;
		/** The port's own: the instance the world page was opened on stands out in its list. */
		bold?: boolean;
		class?: string;
	} = $props();

	const view = $derived(instanceNameView(parseLocation(location), { displayName, shortName, worldDialogShortName, currentUserId }));
</script>

<div class={cn('flex min-w-0 items-center gap-2 text-muted-foreground', className)}>
	<span class={cn('flags inline-block shrink-0', view.region)} title={view.regionTitle}></span>
	<button type="button" class={cn('min-w-0 cursor-pointer truncate text-left text-foreground', bold && 'font-bold')} title={view.title} onclick={() => (instanceDialogs.launch = { location, shortName })}>
		{#if view.unlocked}<LockOpen class="mr-1.25 inline-block size-4" />{/if}<span>#{view.name}</span>
	</button>
	<Badge variant="outline" class="shrink-0 border-muted-foreground/30 bg-transparent font-medium text-foreground/75">{view.access}</Badge>
	{#if view.strict}<Lock class="size-4 shrink-0 text-muted-foreground" />{/if}
</div>
