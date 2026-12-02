<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { copyOrSayFailed } from '#lib/helpers/feedback.js';
	import ViewableImage from '#lib/components/common/viewable-image.svelte';
	import CalendarEventDetails from '#lib/components/tools/calendar-event-details.svelte';
	import { groupHref, imageSrc, vrchatUrl } from '#lib/api/links.js';
	import { eventBanner } from '#lib/nav/calendar-event-banner.js';
	import { cn } from '#lib/utils.js';
	import Pencil from '@lucide/svelte/icons/pencil';
	import ImageIcon from '@lucide/svelte/icons/image';
	import Repeat from '@lucide/svelte/icons/repeat';
	import Share2 from '@lucide/svelte/icons/share-2';
	import Star from '@lucide/svelte/icons/star';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Card from '#lib/components/ui/card/index.js';
	import * as HoverCard from '#lib/components/ui/hover-card/index.js';
	import { formatDateFilter } from '#lib/helpers/format.js';
	import type { CalendarEvent, CalendarGroup } from '#lib/nav/tools.js';

	// The original's GroupCalendarEventCard and GroupCalendarEventDetails: banner, title, time and
	// access, share and follow buttons, and the details on hover. An event with no banner shows its
	// group's icon when it came with one (upstream 0ab47294).

	let {
		event,
		group,
		mode,
		isFollowing = false,
		onfollow,
		onmessage,
		onedit,
		class: className = ''
	}: {
		event: CalendarEvent;
		group?: CalendarGroup;
		mode: 'timeline' | 'grid';
		isFollowing?: boolean;
		onfollow: (event: CalendarEvent) => void;
		onmessage: (message: string) => void;
		/** Shown only with group-calendar-manage in the event's group, as the original's canManageEvent. */
		onedit?: (event: CalendarEvent) => void;
		/** For a card that fills its grid column (Explore Instances' events) instead of the fixed width. */
		class?: string;
	} = $props();

	let bannerError = $state(false);
	const banner = $derived(eventBanner(event, group, bannerError));
	const capitalize = (text: string | null) => (text ? text.charAt(0).toUpperCase() + text.slice(1) : '');
	const time = $derived(
		mode === 'timeline'
			? `${formatDateFilter(event.startsAt, 'time')} - ${formatDateFilter(event.endsAt, 'time')}`
			: `${formatDateFilter(event.startsAt, 'short')} - ${formatDateFilter(event.endsAt, 'short')}`
	);

	async function copyLink() {
		// The page showing the card says that it was copied (onmessage); a refused clipboard is said by
		// copyOrSayFailed alone. The original's copyEventLink says "copied" without waiting to see.
		if (await copyOrSayFailed(`${vrchatUrl('group', event.ownerId)}/calendar/${event.id}`)) onmessage(m.dialog_group_calendar_event_card_copied_event_link());
	}
</script>

<HoverCard.Root openDelay={200} closeDelay={100}>
	<HoverCard.Trigger>
		{#snippet child({ props })}
			<div {...props}>
				<Card.Root class={cn('group relative w-56 gap-0 overflow-hidden p-0 hover:bg-accent hover:shadow-sm', className)}>
					{#if banner.kind === 'banner'}
						<ViewableImage src={banner.url} imageClass="h-24 w-full object-cover" onerror={() => (bannerError = true)} />
					{:else}
						<div class="flex h-24 min-h-16 items-center justify-center bg-muted">
							{#if banner.kind === 'owner-icon'}
								<img src={imageSrc(banner.url)} alt="" loading="lazy" class="size-14 rounded-lg object-cover opacity-80" />
							{:else}
								<ImageIcon class="size-6 text-muted-foreground" />
							{/if}
						</div>
					{/if}
					<div class="flex flex-col gap-1 p-2 text-xs">
						{#if mode === 'timeline'}<a class="block truncate text-muted-foreground hover:underline" href={groupHref(event.ownerId)}>{group?.name}</a>{/if}
						<div class="line-clamp-2 text-sm font-medium">
							{#if event.seriesId}<span title={m.dialog_group_calendar_event_card_repeating_event_tooltip()}><Repeat class="inline size-4" /></span>{/if}
							{event.title}
						</div>
						<div class="flex items-center justify-between gap-2 text-muted-foreground">
							<span class={mode === 'grid' ? 'text-2xs' : ''}>{time}</span>
							<span>{capitalize(event.accessType)}</span>
						</div>
					</div>
					<div class="absolute top-1 right-1 flex gap-1">
						{#if onedit}
							<Button size="icon-xs" variant="secondary" class="rounded-full" aria-label={m.dialog_group_event_edit_edit_header()} onclick={() => onedit(event)}><Pencil class="size-3" /></Button>
						{/if}
						<Button size="icon-xs" variant="secondary" class="rounded-full" aria-label="Copy event link" onclick={copyLink}><Share2 class="size-3" /></Button>
						<Button size="icon-xs" variant={isFollowing ? 'default' : 'secondary'} class="rounded-full" aria-label={isFollowing ? 'Stop following' : 'Follow'} onclick={() => onfollow(event)}>
							<Star class="size-3" fill={isFollowing ? 'currentColor' : 'none'} />
						</Button>
					</div>
				</Card.Root>
			</div>
		{/snippet}
	</HoverCard.Trigger>
	<HoverCard.Content side="right" align="start" class="w-125 p-3">
		<CalendarEventDetails {event} {onmessage} />
	</HoverCard.Content>
</HoverCard.Root>
