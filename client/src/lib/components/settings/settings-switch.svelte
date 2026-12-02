<script lang="ts">
	import { Switch } from '#lib/components/ui/switch/index.js';
	import SettingsItem from './settings-item.svelte';

	// A settings row with a switch, the original's SettingsItem around a Switch. The row is a label,
	// so clicking anywhere on it flips the switch, and the switch is named by the row's label.
	let {
		label,
		description = '',
		checked,
		disabled = false,
		onchange
	}: { label: string; description?: string; checked: boolean; disabled?: boolean; onchange: (checked: boolean) => void } = $props();
</script>

<SettingsItem {label} {description} toggle>
	<Switch {checked} {disabled} aria-label={label} onCheckedChange={onchange} />
</SettingsItem>
