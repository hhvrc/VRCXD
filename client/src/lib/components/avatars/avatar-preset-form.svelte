<script lang="ts">
	import { untrack } from 'svelte';
	import { m } from '#lib/paraglide/messages.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Checkbox } from '#lib/components/ui/checkbox/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import { Label } from '#lib/components/ui/label/index.js';
	import type { ControlValue, LiveControl, VoiceProfile } from '#lib/avatars/voice-controls-api.js';
	import { editFor, groupControls, isInverted, NAME_MAX, PRESET_MAX, presetProblem, settable, valueText, type PresetProblem } from '#lib/avatars/voice-controls.js';

	// What the preset dialog holds, for a new preset or to save one again. Mounted when it opens.
	let {
		controls: all,
		profile,
		avatarId,
		replacing,
		saving,
		onsave,
		oncancel
	}: {
		controls: LiveControl[];
		profile: VoiceProfile;
		avatarId: string;
		/** The preset to save again; none for a new one. */
		replacing?: string;
		saving: boolean;
		onsave: (name: string, values: Record<string, ControlValue>) => void;
		oncancel: () => void;
	} = $props();

	// A value that could not be set again would have the whole preset refused.
	const controls = $derived(all.filter(settable));
	const before = untrack(() => (replacing === undefined ? [] : Object.keys(profile.presets[replacing]?.values ?? {})));
	let name = $state(untrack(() => replacing ?? ''));
	// A new one starts with the whole outfit, unless that is more than a preset holds.
	let selected = $state.raw(new Set(untrack(() => (replacing !== undefined ? before : controls.length <= PRESET_MAX ? controls.map((c) => c.key) : []))));
	let problem = $state<PresetProblem | null>(null);

	const groups = $derived(groupControls(controls, profile, avatarId));
	const chosen = $derived(controls.filter((c) => selected.has(c.key)));
	const dropped = $derived(before.filter((key) => !controls.some((c) => c.key === key)).length);
	const problems: Record<PresetProblem, () => string> = {
		invalid: () => m.avatar_controls_preset_invalid({ max: NAME_MAX }),
		taken: () => m.avatar_controls_preset_taken(),
		empty: () => m.avatar_controls_preset_none(),
		tooMany: () => m.avatar_controls_preset_too_many({ max: PRESET_MAX })
	};

	const textOf = (control: LiveControl) =>
		valueText(control, control.value, isInverted(control, editFor(profile, avatarId, control.key)), m.avatar_controls_on(), m.avatar_controls_off());

	function select(keys: string[], on: boolean) {
		const next = new Set(selected);
		for (const key of keys) {
			if (on) next.add(key);
			else next.delete(key);
		}
		selected = next;
		problem = null;
	}

	function submit(event: SubmitEvent) {
		event.preventDefault();
		if (saving) return;
		const wanted = name.trim();
		problem = presetProblem(wanted, chosen.length, profile, replacing);
		if (!problem) onsave(wanted, Object.fromEntries(chosen.map((c) => [c.key, c.value])));
	}
</script>

<form class="grid min-h-0 min-w-0 gap-4" onsubmit={submit}>
	{#if replacing === undefined}
		<div class="grid gap-2">
			<Label for="preset-name">{m.avatar_controls_preset_name()}</Label>
			<Input id="preset-name" bind:value={name} autocomplete="off" placeholder={m.avatar_controls_preset_name_placeholder()} oninput={() => (problem = null)} />
		</div>
	{/if}
	<div class="flex items-center gap-2">
		<span class={['flex-1 text-xs tabular-nums', chosen.length > PRESET_MAX ? 'text-destructive' : 'text-muted-foreground']}>{m.avatar_controls_preset_selected({ count: chosen.length, max: PRESET_MAX })}</span>
		<Button type="button" variant="ghost" size="sm" onclick={() => select(controls.map((c) => c.key), true)}>{m.avatar_controls_preset_all()}</Button>
		<Button type="button" variant="ghost" size="sm" onclick={() => select([...selected], false)}>{m.avatar_controls_preset_clear()}</Button>
	</div>
	<div class="max-h-[45vh] overflow-y-auto rounded-lg border">
		{#each groups as group (group.menu)}
			{@const keys = group.controls.map((c) => c.key)}
			{@const count = keys.filter((key) => selected.has(key)).length}
			<div class="border-b last:border-b-0">
				<label class="sticky top-0 z-10 flex cursor-pointer items-center gap-2 bg-muted px-3 py-1.5 text-xs font-medium">
					<Checkbox bind:checked={() => count === keys.length, (on) => select(keys, on === true)} indeterminate={count > 0 && count < keys.length} />
					<span class="truncate">{group.menu || m.avatar_controls_menu_other()}</span>
				</label>
				{#each group.controls as control (control.key)}
					<label class="flex cursor-pointer items-center gap-2 px-3 py-1.5 hover:bg-accent">
						<Checkbox bind:checked={() => selected.has(control.key), (on) => select([control.key], on === true)} />
						<span class="min-w-0 flex-1 truncate" title={control.key}>{control.label || control.key}</span>
						<span class="text-xs text-muted-foreground tabular-nums">{textOf(control)}</span>
					</label>
				{/each}
			</div>
		{/each}
	</div>
	{#if dropped}<p class="text-xs text-muted-foreground">{m.avatar_controls_preset_dropped({ count: dropped })}</p>{/if}
	{#if problem}<p class="text-xs text-destructive" role="alert">{problems[problem]()}</p>{/if}
	<Dialog.Footer>
		<Button type="button" variant="secondary" onclick={oncancel}>{m.common_actions_cancel()}</Button>
		<Button type="submit" disabled={saving}>{m.avatar_controls_save()}</Button>
	</Dialog.Footer>
</form>
