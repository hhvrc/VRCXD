<script lang="ts">
	import { untrack } from 'svelte';
	import { m } from '#lib/paraglide/messages.js';
	import X from '@lucide/svelte/icons/x';
	import OptionPicker, { type PickerOption } from '#lib/components/common/option-picker.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import { Label } from '#lib/components/ui/label/index.js';
	import * as ToggleGroup from '#lib/components/ui/toggle-group/index.js';
	import type { ControlEdit, LiveControl, VoiceProfile } from '#lib/avatars/voice-controls-api.js';
	import { addAliases, ALIAS_MAX, aliasesOf, aliasProblem, editFor, NAME_MAX } from '#lib/avatars/voice-controls.js';

	// What the edit dialog of one control holds. It is mounted when the dialog opens, so it starts
	// from the saved edit and what is read meanwhile does not undo what is typed.
	let {
		control,
		controls,
		profile,
		avatarId,
		saving,
		onsave,
		oncancel
	}: {
		control: LiveControl;
		controls: LiveControl[];
		profile: VoiceProfile;
		avatarId: string;
		saving: boolean;
		onsave: (edit: ControlEdit) => void;
		oncancel: () => void;
	} = $props();

	const saved = untrack(() => editFor(profile, avatarId, control.key));
	let aliases = $state([...(saved?.aliases ?? [])]);
	let direction = $state(saved?.inverted == null ? 'auto' : saved.inverted ? 'inverted' : 'normal');
	let links = $state([...(saved?.links ?? [])]);
	let draft = $state('');
	let problem = $state('');

	/** Names the agent finds by itself; they need no saving. */
	const known = $derived(aliasesOf(null, avatarId, control).filter((name) => !saved?.aliases.includes(name)));

	const linkOptions = $derived.by((): PickerOption[] => {
		const bools = controls.filter((c) => c.kind === 'bool' && c.key !== control.key);
		const missing = (saved?.links ?? []).filter((key) => !bools.some((c) => c.key === key));
		return [
			...bools.map((c) => ({
				value: c.key,
				label: bools.some((other) => other !== c && other.label === c.label) ? `${c.label} (${c.key})` : c.label || c.key,
				section: c.menu || m.avatar_controls_menu_other()
			})),
			...missing.map((key) => ({ value: key, label: key, section: m.avatar_controls_links_missing() }))
		];
	});

	/** Moves what is typed into the list; false, with the reason shown, when a name cannot be used. */
	function commitDraft(): boolean {
		problem = '';
		const next = addAliases(aliases, draft);
		for (const name of next.slice(aliases.length)) {
			const found = aliasProblem(name, control, controls, profile, avatarId);
			if (!found) continue;
			problem = found === 'taken' ? m.avatar_controls_alias_taken({ name }) : m.avatar_controls_alias_invalid({ max: NAME_MAX });
			return false;
		}
		if (next.length > ALIAS_MAX) {
			problem = m.avatar_controls_alias_too_many({ max: ALIAS_MAX });
			return false;
		}
		aliases = next;
		draft = '';
		return true;
	}

	function submit(event: SubmitEvent) {
		event.preventDefault();
		if (saving || !commitDraft()) return;
		const bool = control.kind === 'bool';
		onsave({
			avatarId,
			key: control.key,
			aliases: [...aliases],
			inverted: !bool || direction === 'auto' ? null : direction === 'inverted',
			links: bool ? [...links] : []
		});
	}
</script>

<form class="grid min-w-0 gap-5" onsubmit={submit}>
	<div class="grid gap-2">
		<Label for="control-alias">{m.avatar_controls_aliases()}</Label>
		<div class="flex min-h-9 flex-wrap items-center gap-1 rounded-lg border border-input px-2 py-1 focus-within:ring-[3px] focus-within:ring-ring/50">
			{#each aliases as name (name)}
				<span class="inline-flex max-w-full items-center gap-1 rounded-md bg-secondary px-2 py-0.5 text-xs text-secondary-foreground">
					<span class="truncate">{name}</span>
					<button
						type="button"
						class="cursor-pointer rounded-sm opacity-70 hover:opacity-100"
						aria-label={m.avatar_controls_alias_remove({ name })}
						onclick={() => (aliases = aliases.filter((other) => other !== name))}><X class="size-3" /></button
					>
				</span>
			{/each}
			<input
				id="control-alias"
				class="min-w-24 flex-1 bg-transparent px-1 text-sm outline-none"
				autocomplete="off"
				placeholder={m.avatar_controls_aliases_placeholder()}
				aria-describedby="control-alias-help"
				aria-invalid={!!problem}
				bind:value={draft}
				onkeydown={(event) => {
					// Enter in an empty box saves, as in any form; one that confirms an IME's word does neither.
					if (event.isComposing || (event.key !== ',' && !(event.key === 'Enter' && draft.trim()))) return;
					event.preventDefault();
					commitDraft();
				}}
			/>
		</div>
		{#if problem}<p class="text-xs text-destructive" role="alert">{problem}</p>{/if}
		<p id="control-alias-help" class="text-xs text-muted-foreground">{m.avatar_controls_aliases_help()}</p>
		{#if known.length}<p class="text-xs text-muted-foreground">{m.avatar_controls_aliases_known({ names: known.join(', ') })}</p>{/if}
	</div>

	{#if control.kind === 'bool'}
		<div class="grid gap-2">
			<Label id="control-direction">{m.avatar_controls_inversion()}</Label>
			<ToggleGroup.Root type="single" variant="outline" aria-labelledby="control-direction" bind:value={() => direction, (value) => value && (direction = value)}>
				<ToggleGroup.Item value="auto" class="px-3">{m.avatar_controls_inversion_auto()}</ToggleGroup.Item>
				<ToggleGroup.Item value="normal" class="px-3">{m.avatar_controls_inversion_normal()}</ToggleGroup.Item>
				<ToggleGroup.Item value="inverted" class="px-3">{m.avatar_controls_inversion_inverted()}</ToggleGroup.Item>
			</ToggleGroup.Root>
			<p class="text-xs text-muted-foreground">{m.avatar_controls_inversion_help()}</p>
		</div>
		<div class="grid min-w-0 gap-2" role="group" aria-labelledby="control-links">
			<Label id="control-links">{m.avatar_controls_links()}</Label>
			<OptionPicker options={linkOptions} bind:values={links} multiple placeholder={m.avatar_controls_links_placeholder()} />
			<p class="text-xs text-muted-foreground">{m.avatar_controls_links_help()}</p>
		</div>
	{/if}

	<Dialog.Footer>
		<Button type="button" variant="secondary" onclick={oncancel}>{m.common_actions_cancel()}</Button>
		<Button type="submit" disabled={saving}>{m.avatar_controls_save()}</Button>
	</Dialog.Footer>
</form>
