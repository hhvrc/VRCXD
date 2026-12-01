<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import TriangleAlert from '@lucide/svelte/icons/triangle-alert';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import { formatDateFilter } from '#lib/helpers/format.js';
	import { cn } from '#lib/utils.js';

	// The original's InstanceClosedWarning (upstream c81158dc): the orange triangle beside a closed
	// instance, with when it closed on hover. Nothing for an instance that is still open.
	let { closedAt, class: className = '' }: { closedAt?: string | null; class?: string } = $props();
</script>

{#if closedAt}
	<Tooltip.Root delayDuration={300}>
		<Tooltip.Trigger><TriangleAlert class={cn('size-4 shrink-0 text-orange-500', className)} /></Tooltip.Trigger>
		<Tooltip.Content side="top">{m.dialog_user_info_instance_closed_at()}: {formatDateFilter(closedAt, 'long')}</Tooltip.Content>
	</Tooltip.Root>
{/if}
