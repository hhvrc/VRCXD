<script lang="ts">
	import PersonAvatar from '#lib/components/common/person-avatar.svelte';
	import { clock } from '#lib/helpers/clock.svelte.js';
	import { Spinner } from '#lib/components/ui/spinner/index.js';
	import { imageSrc, userHref } from '#lib/api/links.js';
	import type { Friend } from '#lib/api/types.js';
	import { appearance } from '#lib/settings/appearance.svelte.js';
	import { ROW, PERSON_NAME, PERSON_SUBTEXT } from '#lib/details.js';
	import { timeToText } from '#lib/helpers/format.js';
	import { userStatusClass } from '#lib/components/sidebar/sidebar-utils.js';
	import { nameColour } from '#lib/people/user-colour.js';
	import Timer from '#lib/components/common/timer.svelte';
	import Crown from '@lucide/svelte/icons/crown';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { m } from '#lib/paraglide/messages.js';
	import { cn } from '#lib/utils.js';

	// A person in an instance or member list: picture, name, and a line under it. Given the friend
	// row, it also has the original's status ring, icon frame and name colour, and with `timed` the
	// time they have been there (a spinner while traveling), counting up. `since` counts from a given
	// instant instead, as the original's Timer does in the user page's instance card. In an instance's
	// user list (the original's InstanceUserList, upstream c81158dc) a row fills its grid column
	// (`fill`) and the instance's creator wears a yellow crown after the name (`creator`).
	let {
		userId,
		name,
		image,
		detail,
		friend,
		timed = false,
		since,
		creator = false,
		fill = false
	}: { userId: string; name: string; image?: string | null; detail?: string; friend?: Friend; timed?: boolean; since?: string | null; creator?: boolean; fill?: boolean } = $props();

	const now = $derived(clock(1000).now);

	const sinceText = $derived(timed && friend?.locationSince ? timeToText(Math.max(0, now - Date.parse(friend.locationSince))) : '');
</script>

<a class={cn(ROW, fill && 'w-auto min-w-0')} href={userHref(userId)}>
	<PersonAvatar src={imageSrc(image)} statusClass={friend && userStatusClass(friend, friend.pendingOffline)} iconFrame={friend?.iconFrame} />
	<div class="flex-1 overflow-hidden">
		{#if creator}
			<span class="flex items-center gap-1 leading-4.5 font-medium">
				<span class="truncate" style:color={friend ? nameColour(friend, appearance.isDarkMode) : undefined}>{name || userId}</span>
				<Tooltip.Root delayDuration={300}>
					<Tooltip.Trigger>{#snippet child({ props })}<span {...props} class="shrink-0"><Crown class="size-3.5 text-yellow-500" /></span>{/snippet}</Tooltip.Trigger>
					<Tooltip.Content side="top">{m.dialog_user_info_instance_creator()}</Tooltip.Content>
				</Tooltip.Root>
			</span>
		{:else}
			<span class={PERSON_NAME} style:color={friend ? nameColour(friend, appearance.isDarkMode) : undefined}>{name || userId}</span>
		{/if}
		{#if detail}
			<span class={PERSON_SUBTEXT}>{detail}</span>
		{:else if since !== undefined}
			<span class={PERSON_SUBTEXT}>{#if friend?.location === 'traveling'}<Spinner class="mr-1 inline-block" />{/if}<Timer epoch={since} /></span>
		{:else if sinceText}
			<span class={PERSON_SUBTEXT}>{#if friend?.location === 'traveling'}<Spinner class="mr-1 inline-block" />{/if}{sinceText}</span>
		{/if}
	</div>
</a>
