<script lang="ts">
	import UserIcon from '@lucide/svelte/icons/user';
	import * as Avatar from '#lib/components/ui/avatar/index.js';
	import { imageSrc, userHref } from '#lib/api/links.js';
	import { userNames } from '#lib/people/names.svelte.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
	import { cn } from '#lib/utils.js';

	// The original's InstanceCreator (upstream c81158dc): the instance's creator as a small picture
	// and name in the instance's own row, which opens them. A friend's picture and name are the
	// friend list's; anyone else's are what the server knows of them, and the id until it answers.
	let { userId, class: className = '' }: { userId: string; class?: string } = $props();

	const friend = $derived(sidebarData.friends.find((f) => f.userId === userId));
	const name = $derived(friend?.displayName ?? userNames.get(userId) ?? userId);
	const image = $derived(friend?.thumbnailImageUrl ?? userNames.image(userId));
</script>

<a class={cn('group flex min-w-0 cursor-pointer items-center gap-1.5 text-sm', className)} href={userHref(userId)}>
	<Avatar.Root class="size-5">
		<Avatar.Image src={imageSrc(image) ?? undefined} class="object-cover" loading="lazy" />
		<Avatar.Fallback><UserIcon class="size-3 text-muted-foreground" /></Avatar.Fallback>
	</Avatar.Root>
	<span class="truncate text-muted-foreground group-hover:text-foreground group-hover:underline" title={name}>{name}</span>
</a>
