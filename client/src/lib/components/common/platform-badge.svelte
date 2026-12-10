<script lang="ts" module>
	import Apple from '@lucide/svelte/icons/apple';
	import Monitor from '@lucide/svelte/icons/monitor';
	import Smartphone from '@lucide/svelte/icons/smartphone';
	import { m } from '#lib/paraglide/messages.js';

	export type Platform = 'standalonewindows' | 'android' | 'ios';

	// The original's platform badges (the world, avatar and user dialogs, the player list): the
	// platform's colour on the outline, the icon and each note, and the platform's name as the title
	// (the original's tooltips, which say "Quest" on a world's Android badge and "Android" elsewhere;
	// here it is Android throughout). The classes are written out whole so Tailwind sees them.
	const PLATFORMS = {
		standalonewindows: { badge: 'text-platform-pc border-platform-pc!', text: 'text-platform-pc', icon: Monitor, name: () => 'PC' },
		android: { badge: 'text-platform-quest border-platform-quest!', text: 'text-platform-quest', icon: Smartphone, name: () => m.dialog_group_event_edit_platform_values_android() },
		ios: { badge: 'text-platform-ios border-platform-ios!', text: 'text-platform-ios', icon: Apple, name: () => m.dialog_group_event_edit_platform_values_ios() }
	} as const;
</script>

<script lang="ts">
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { cn } from '#lib/utils.js';

	let {
		platform,
		labelled = false,
		notes = [],
		class: className = '',
		iconClass = 'h-4 w-4'
	}: {
		platform: Platform;
		/** The platform's name after the icon, as the user dialog shows it. */
		labelled?: boolean;
		/** Text after the icon, each set off by a rule: the performance rating, the bundle size. */
		notes?: (string | null | undefined)[];
		class?: string;
		iconClass?: string;
	} = $props();

	const style = $derived(PLATFORMS[platform]);
	const Icon = $derived(style.icon);
</script>

<Badge variant="outline" class={cn(style.badge, className)} title={style.name()} data-platform={platform}>
	<Icon class={cn(style.text, iconClass)} />{#if labelled}{' '}{style.name()}{/if}
	{#each notes.filter(Boolean) as note, i (i)}<span class="{style.text} ml-1.5 border-l-[0.8px] border-solid pl-1.5">{note}</span>{/each}
</Badge>
