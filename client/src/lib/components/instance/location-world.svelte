<script lang="ts">
	import { closedInstances } from '#lib/instances/instance-launch.svelte.js';
	import { parseLocation } from '#lib/instances/location.js';
	import InstanceCategory from '#lib/components/instance/instance-category.svelte';
	import InstanceClosedWarning from '#lib/components/instance/instance-closed-warning.svelte';
	import InstanceName from '#lib/components/instance/instance-name.svelte';
	import { groupNames } from '#lib/people/names.svelte.js';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';
	import { cn } from '#lib/utils.js';

	// The original's LocationWorld pill: the category icon, the instance's name (InstanceName: region
	// flag, "#name" that opens the launch dialog, the access type as a badge, the strict lock), the
	// group (opens it) and the closed-at warning.
	let {
		location,
		shortName = '',
		worldDialogShortName = '',
		currentUserId = '',
		groupHint = '',
		displayName = '',
		bold = false,
		class: className = ''
	}: {
		location: string;
		shortName?: string | null;
		worldDialogShortName?: string | null;
		currentUserId?: string | null;
		groupHint?: string;
		/** The instance's own display name, when VRChat gave one. */
		displayName?: string | null;
		bold?: boolean;
		class?: string;
	} = $props();

	const L = $derived(parseLocation(location));
	const groupName = $derived(L.isRealInstance && L.groupId ? groupHint || groupNames.get(L.groupId) || L.groupId : '');
	const closedAt = $derived(L.isRealInstance ? closedInstances.get(location) : undefined);
</script>

<div class={cn('flex min-w-0 items-center gap-2 overflow-hidden rounded-full border border-muted-foreground/10 px-2 py-0.5 text-muted-foreground', className)}>
	{#if L.isRealInstance}<InstanceCategory {location} />{/if}
	<InstanceName {location} {shortName} {worldDialogShortName} {currentUserId} {displayName} {bold} />
	{#if groupName}
		<button type="button" class="min-w-0 shrink cursor-pointer truncate" title={groupName} onclick={() => L.groupId && userDialog.openGroup(L.groupId)}>({groupName})</button>
	{/if}
	<InstanceClosedWarning class="my-auto" {closedAt} />
</div>
