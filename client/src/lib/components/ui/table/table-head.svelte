<script lang="ts">
	import { cn, type WithElementRef } from "#lib/utils.js";
	import type { HTMLThAttributes } from "svelte/elements";

	let {
		ref = $bindable(null),
		class: className,
		children,
		...restProps
	}: WithElementRef<HTMLThAttributes> = $props();
</script>

<th bind:this={ref} data-slot="table-head" class={cn("text-foreground h-10 px-2 in-[.is-compact-table]:h-8! in-[.is-compact-table]:px-2! in-[.is-dense-table]:h-8! text-left align-middle font-medium whitespace-nowrap [&:has([role=checkbox])]:pr-0", className)} {...restProps}>
	{@render children?.()}
</th>
