<script lang="ts">
	import UsersRound from '@lucide/svelte/icons/users-round';
	import * as Avatar from '#lib/components/ui/avatar/index.js';
	import { groupHref, imageSrc } from '#lib/api/links.js';
	import { groupNames } from '#lib/people/names.svelte.js';
	import { cn } from '#lib/utils.js';

	// The original's InstanceGroup (upstream c81158dc): the group a group instance belongs to, as its
	// icon and name in the instance's own row, which opens the group. Both come with the one read of
	// the group its name already costs; the id stands in until it answers.
	let { groupId, class: className = '' }: { groupId: string; class?: string } = $props();

	const name = $derived(groupNames.get(groupId) ?? groupId);
	const icon = $derived(groupNames.image(groupId));
</script>

<a class={cn('group flex min-w-0 cursor-pointer items-center gap-1.5 text-sm', className)} href={groupHref(groupId)}>
	<Avatar.Root class="size-5 rounded-md">
		<Avatar.Image src={imageSrc(icon) ?? undefined} class="object-cover" loading="lazy" />
		<Avatar.Fallback><UsersRound class="size-3 text-muted-foreground" /></Avatar.Fallback>
	</Avatar.Root>
	<span class="truncate text-muted-foreground group-hover:text-foreground group-hover:underline" title={name}>{name}</span>
</a>
