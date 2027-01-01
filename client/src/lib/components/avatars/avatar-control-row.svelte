<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import ArrowUpDown from '@lucide/svelte/icons/arrow-up-down';
	import LinkIcon from '@lucide/svelte/icons/link';
	import Pencil from '@lucide/svelte/icons/pencil';
	import NumberField from '#lib/components/common/number-field.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Slider } from '#lib/components/ui/slider/index.js';
	import { Switch } from '#lib/components/ui/switch/index.js';
	import type { ControlEdit, ControlValue, LiveControl } from '#lib/avatars/voice-controls-api.js';
	import { flip, isInverted } from '#lib/avatars/voice-controls.js';

	let {
		control,
		edit,
		disabled = false,
		canEdit = true,
		onset,
		onedit
	}: {
		control: LiveControl;
		edit?: ControlEdit;
		disabled?: boolean;
		canEdit?: boolean;
		onset: (value: ControlValue) => void;
		onedit: () => void;
	} = $props();

	/** The first options of a selector as buttons; VRChat does not say how many it has, so the rest are typed. */
	const OPTIONS = [0, 1, 2, 3, 4, 5, 6, 7];

	const name = $derived(control.label || control.key);
	const inverted = $derived(isInverted(control, edit));
	const number = $derived(Number(control.value));
	/** Where the slider is while it is dragged; a value read meanwhile must not pull it back. */
	let dragged = $state<number | null>(null);
	const shown = $derived(dragged ?? number);
</script>

<div class="flex flex-col gap-2 px-3 py-2.5" data-control={control.key}>
	<div class="flex min-w-0 items-center gap-2">
		<div class="min-w-0 flex-1">
			<div class="flex min-w-0 flex-wrap items-center gap-1.5">
				<span class="truncate text-sm font-medium" title={control.key}>{name}</span>
				{#if inverted}<Badge variant="outline"><ArrowUpDown />{m.avatar_controls_inverted()}</Badge>{/if}
				{#if edit?.links.length}<Badge variant="outline" title={edit.links.join('\n')}><LinkIcon />{m.avatar_controls_linked({ count: edit.links.length })}</Badge>{/if}
			</div>
			{#if edit?.aliases.length}<p class="truncate text-xs text-muted-foreground" title={edit.aliases.join(', ')}>{edit.aliases.join(', ')}</p>{/if}
		</div>
		{#if control.kind === 'bool'}
			<Switch bind:checked={() => flip(control.value, inverted), (on) => onset(flip(on, inverted))} {disabled} aria-label={name} />
		{:else if control.kind === 'float'}
			<NumberField
				class="w-28"
				value={Math.round(number * 100)}
				min={-100}
				max={100}
				step={5}
				{disabled}
				ariaLabel={m.avatar_controls_percent({ name })}
				onchange={(percent) => onset(percent / 100)}
			/>
		{:else}
			<NumberField class="w-28" value={number} min={0} max={255} {disabled} ariaLabel={m.avatar_controls_number({ name })} onchange={onset} />
		{/if}
		<Button size="icon-sm" variant="ghost" class="rounded-full" disabled={!canEdit} aria-label={m.avatar_controls_edit({ name })} onclick={onedit}><Pencil class="size-4" /></Button>
	</div>
	{#if control.kind === 'float'}
		<!-- A radial menu gives 0 to 1. Only a puppet's axis goes below, so the slider does when the value is there. -->
		<Slider
			type="single"
			class="py-1.5"
			value={shown}
			min={number < 0 ? -1 : 0}
			max={1}
			step={0.01}
			{disabled}
			thumbLabel={name}
			onValueChange={(value: number) => (dragged = value)}
			onValueCommit={(value: number) => {
				dragged = null;
				onset(value);
			}}
		/>
	{:else if control.kind === 'int'}
		<div class="flex flex-wrap gap-1">
			{#each OPTIONS as option (option)}
				<Button
					size="sm"
					variant={number === option ? 'default' : 'outline'}
					class="h-7 min-w-8 px-2 tabular-nums"
					{disabled}
					aria-pressed={number === option}
					aria-label={m.avatar_controls_option({ name, value: option })}
					onclick={() => number !== option && onset(option)}>{option}</Button
				>
			{/each}
		</div>
	{/if}
</div>
