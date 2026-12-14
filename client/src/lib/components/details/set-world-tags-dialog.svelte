<script lang="ts">
	import { toastError } from '#lib/helpers/feedback.js';
	import { m } from '#lib/paraglide/messages.js';
	import { untrack } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { api } from '#lib/api/client.js';
	import { worldTagsForm, worldTagsSave } from '#lib/content/set-world-tags.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Checkbox } from '#lib/components/ui/checkbox/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import { Textarea } from '#lib/components/ui/textarea/index.js';

	// The original's SetWorldTagsDialog: content warnings, world settings, author tags and the
	// default content settings, saved as the world's tags and disabledPropAbilities.
	let {
		open = $bindable(false),
		path,
		oldTags = [],
		oldDisabledPropAbilities = [],
		oldAiDisclosure = '',
		onsaved
	}: { open?: boolean; path: string; oldTags?: string[]; oldDisabledPropAbilities?: string[]; oldAiDisclosure?: string; onsaved: () => void } = $props();

	const world = () => ({ tags: oldTags, disabledPropAbilities: oldDisabledPropAbilities, aiDisclosure: oldAiDisclosure });
	let form = $state(worldTagsForm({}));
	let saving = $state(false);

	$effect(() => {
		if (open) untrack(() => (form = worldTagsForm(world())));
	});

	async function save() {
		saving = true;
		try {
			await api.put(path, worldTagsSave(form, world()));
			toast.success('Tags updated');
			open = false;
			onsaved();
		} catch (err) {
			toastError(err);
		} finally {
			saving = false;
		}
	}
</script>

{#snippet option(label: string, box: Exclude<keyof typeof form, 'authorTags' | 'contentTags' | 'aiDisclosure'>, extra = '')}
	<label class="inline-flex items-center gap-2 {extra}">
		<Checkbox checked={form[box]} onCheckedChange={(value) => (form[box] = value === true)} />
		<span>{label}</span>
	</label>
{/snippet}

<Dialog.Root bind:open>
	<Dialog.Content class="max-h-[85vh] gap-1 overflow-y-auto sm:max-w-100">
		<Dialog.Header>
			<Dialog.Title>{m.dialog_set_world_tags_header()}</Dialog.Title>
		</Dialog.Header>

		{@render option('Disable avatar scaling', 'avatarScalingDisabled', 'mt-2')}
		{@render option('Disable focus view', 'focusViewDisabled')}
		{@render option('Enable world debugging for others', 'debugAllowed')}
		<div class="mt-2 text-xs">{m.dialog_set_world_tags_author_tags()}<br /></div>
		<Textarea bind:value={form.authorTags} rows={2} class="mt-2 resize-none" />
		<div class="mt-2 text-xs">{m.dialog_set_world_tags_content_tags()}<br /></div>
		{@render option('Horror', 'contentHorror')}
		{@render option('Gore', 'contentGore')}
		{@render option('Violence', 'contentViolence')}
		{@render option('Adult', 'contentAdult')}
		{@render option('Sexual', 'contentSex')}
		<div class="mt-2 text-xs">{m.dialog_set_world_tags_default_content_settings()}<br /></div>
		{@render option('Emoji', 'emoji')}
		{@render option('Stickers', 'stickers')}
		{@render option('Sharing Pedestals', 'pedestals')}
		{@render option('Prints', 'prints')}
		{@render option('Drones', 'drones')}
		{@render option('Items', 'items')}
		{@render option('Third Person', 'thirdPerson')}
		{@render option('Props that Modify Player Movement', 'propMovement')}
		<div class="mt-2 text-xs">{m.dialog_set_world_tags_ai_tags()}<br /></div>
		{@render option(m.dialog_set_world_tags_ai_assets(), 'aiAssets')}
		{@render option(m.dialog_set_world_tags_ai_code(), 'aiCode')}
		{@render option(m.dialog_set_world_tags_ai_other(), 'aiOther')}
		{@render option(m.dialog_set_world_tags_ai_none(), 'aiNone')}
		<div class="mt-2 text-xs">{m.dialog_set_world_tags_ai_disclosure()}<br /></div>
		<Textarea bind:value={form.aiDisclosure} rows={2} aria-label={m.dialog_set_world_tags_ai_disclosure()} class="mt-2 resize-none" />

		<Dialog.Footer>
			<div class="flex gap-2">
				<Button variant="secondary" onclick={() => (open = false)}>{m.dialog_set_world_tags_cancel()}</Button>
				<Button disabled={saving} onclick={save}>{m.dialog_set_world_tags_save()}</Button>
			</div>
		</Dialog.Footer>
	</Dialog.Content>
</Dialog.Root>
