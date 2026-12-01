<script lang="ts">
	import Clock from '@lucide/svelte/icons/clock';
	import { toast } from 'svelte-sonner';
	import CalendarEventCard from '#lib/components/tools/calendar-event-card.svelte';
	import { formatDateFilter } from '#lib/helpers/format.js';
	import { eventTimeGroups, type ExploreEvent } from '#lib/instances/explore-instances.js';

	// The original's ExploreEvents (upstream 0ab47294): a shelf of calendar events, under a heading
	// for each start time, earliest first, as the calendar's own cards. The group's name is the one
	// the event came with; the card opens the group.
	let { events, onfollow }: { events: ExploreEvent[]; onfollow: (event: ExploreEvent) => void } = $props();

	// dayjs's "ddd" in the original: the short weekday before the time.
	const label = (startsAt: string) => `${new Date(startsAt).toLocaleDateString('en', { weekday: 'short' })} ${formatDateFilter(startsAt, 'time')}`;
	const timeGroups = $derived(eventTimeGroups(events, label));
</script>

<div class="flex flex-col gap-4 pt-2 pr-2">
	{#each timeGroups as group (group.key)}
		<div>
			<div class="mb-2 flex items-center gap-2 text-sm font-semibold">
				<Clock class="size-4 text-muted-foreground" />
				{group.label}
			</div>
			<div class="grid gap-3" style="grid-template-columns: repeat(auto-fill, minmax(280px, 1fr))">
				{#each group.events as event (event.id)}
					<CalendarEventCard
						class="w-full"
						{event}
						group={{ name: event.ownerName }}
						mode="timeline"
						isFollowing={!!event.userInterest?.isFollowing}
						onfollow={(changed) => onfollow(changed as ExploreEvent)}
						onmessage={(message) => toast.success(message)}
					/>
				{/each}
			</div>
		</div>
	{/each}
</div>
