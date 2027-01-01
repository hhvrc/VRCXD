<script lang="ts" generics="T extends string">
	import * as Select from '#lib/components/ui/select/index.js';
	import SettingsItem from './settings-item.svelte';

	// A settings row with a single choice: the trigger shows the chosen option's label, or
	// `selected` when the caller names the choice itself (a state no option stands for).
	let {
		label,
		description = '',
		options,
		value,
		selected,
		disabled = false,
		onchange
	}: {
		label: string;
		description?: string;
		options: readonly { value: T; label: string }[];
		value: T;
		selected?: string;
		disabled?: boolean;
		onchange: (value: T) => void;
	} = $props();
</script>

<SettingsItem {label} {description}>
	<Select.Root type="single" {value} {disabled} onValueChange={(v) => onchange(v as T)}>
		<Select.Trigger size="sm" aria-label={label}>{selected ?? options.find((o) => o.value === value)?.label ?? value}</Select.Trigger>
		<Select.Content>
			{#each options as option (option.value)}<Select.Item value={option.value} label={option.label} />{/each}
		</Select.Content>
	</Select.Root>
</SettingsItem>
