<script lang="ts">
	import { onMount, untrack } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { m } from '#lib/paraglide/messages.js';
	import ArrowLeft from '@lucide/svelte/icons/arrow-left';
	import Crosshair from '@lucide/svelte/icons/crosshair';
	import ImageIcon from '@lucide/svelte/icons/image';
	import Pencil from '@lucide/svelte/icons/pencil';
	import Plus from '@lucide/svelte/icons/plus';
	import Trash2 from '@lucide/svelte/icons/trash-2';
	import ClearableInput from '#lib/components/common/clearable-input.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Card from '#lib/components/ui/card/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import { Spinner } from '#lib/components/ui/spinner/index.js';
	import * as ToggleGroup from '#lib/components/ui/toggle-group/index.js';
	import { imageSrc } from '#lib/api/links.js';
	import { toastError } from '#lib/helpers/feedback.js';
	import { formatDate, formatDateFilter } from '#lib/helpers/format.js';
	import { EMPTY_STATE } from '#lib/styles.js';
	import type { ControlEdit, ControlKind, ControlValue, LiveControl } from '#lib/avatars/voice-controls-api.js';
	import { editFor, groupControls, presetsFor, type AvatarPreset } from '#lib/avatars/voice-controls.js';
	import { VoiceControls } from '#lib/avatars/voice-controls.svelte.js';
	import AvatarControlForm from './avatar-control-form.svelte';
	import AvatarControlRow from './avatar-control-row.svelte';
	import AvatarPresetForm from './avatar-preset-form.svelte';

	// Everything about the controls of the avatar worn now: setting them, finding one by using it in
	// the game, naming them for voice, presets, and what the PC last did. Mounted per account.
	let { owner }: { owner: string } = $props();

	const store = untrack(() => new VoiceControls(owner));
	onMount(() => {
		store.start();
		return () => store.stop();
	});

	let search = $state('');
	let kind = $state<ControlKind | 'all'>('all');
	// Each dialog names the avatar it was opened for, and is gone when another one is put on. It stays
	// while none is reported, as when the person changes instance.
	let editing = $state.raw<{ avatarId: string; control: LiveControl; controls: LiveControl[] } | null>(null);
	let preset = $state.raw<{ avatarId: string; replacing?: string } | null>(null);
	let deleting = $state<string | null>(null);

	const stillFor = (avatarId: string) => !!store.profile && (!store.avatarId || store.avatarId === avatarId);
	const editOpen = $derived(!!editing && stillFor(editing.avatarId));
	const presetOpen = $derived(!!preset && stillFor(preset.avatarId));
	const groups = $derived(groupControls(store.controls, store.profile, store.avatarId, search, kind));
	const presets = $derived(presetsFor(store.profile, store.avatarId, store.controls));
	const picked = $derived(store.picked.map((key) => store.controls.find((c) => c.key === key)).filter((c) => c !== undefined));

	/** Runs what was asked for, and says why when it failed. */
	async function attempt(work: () => Promise<unknown>, done?: string): Promise<boolean> {
		try {
			await work();
		} catch (err) {
			toastError(err);
			return false;
		}
		if (done) toast.success(done);
		return true;
	}

	async function saveEdit(edit: ControlEdit) {
		if (await attempt(() => store.saveEdit(edit), m.avatar_controls_saved())) editing = null;
	}

	async function savePreset(name: string, values: Record<string, ControlValue>) {
		const target = preset;
		if (!target) return;
		if (await attempt(() => store.savePreset(name, { avatarId: target.avatarId, values }, target.replacing), m.avatar_controls_preset_saved({ name }))) preset = null;
	}

	const applyPreset = (item: AvatarPreset) => attempt(() => store.apply(item.values), m.avatar_controls_preset_applied({ name: item.name }));

	async function deletePreset(name: string) {
		if (await attempt(() => store.deletePreset(name))) deleting = null;
	}
</script>

{#snippet row(control: LiveControl)}
	<AvatarControlRow
		{control}
		edit={editFor(store.profile, store.avatarId, control.key)}
		disabled={!store.live}
		canEdit={!!store.profile}
		onset={(value) => attempt(() => store.set(control.key, value))}
		onedit={() => (editing = { avatarId: store.avatarId, control, controls: store.controls })}
	/>
{/snippet}

<!-- The columns follow the width between the two sidebars, not the window's. -->
<div class="@container h-full overflow-y-auto p-4">
	<div class="flex flex-wrap items-center gap-3">
		<Button variant="ghost" size="sm" href="/my-avatars"><ArrowLeft class="size-4" />{m.nav_tooltip_my_avatars()}</Button>
		{#if store.avatar?.thumbnailImageUrl}
			<img src={imageSrc(store.avatar.thumbnailImageUrl)} alt="" class="dim-thumbnail h-12 w-16 rounded-md object-cover" />
		{:else}
			<div class="flex h-12 w-16 items-center justify-center rounded-md bg-muted"><ImageIcon class="size-5 text-muted-foreground" /></div>
		{/if}
		<div class="min-w-0 flex-1">
			<h1 class="text-lg font-semibold">{m.avatar_controls_title()}</h1>
			<p class="truncate text-xs text-muted-foreground">{store.avatar?.name ?? (store.avatarId || m.avatar_controls_waiting())}</p>
		</div>
		{#if store.applying}<Spinner />{/if}
		<Badge variant={store.live ? 'default' : 'outline'} data-testid="controls-live">{store.live ? m.avatar_controls_live() : m.avatar_controls_offline()}</Badge>
	</div>

	{#if store.error}
		<div class="mt-4 rounded-lg border border-destructive/40 bg-destructive/5 px-3 py-2 text-sm" role="alert">
			<p>{m.avatar_controls_read_failed({ error: store.error })}</p>
			{#if store.controls.length}<p class="text-xs text-muted-foreground">{m.avatar_controls_stale()}</p>{/if}
		</div>
	{/if}
	{#if store.profileError}
		<div class="mt-4 flex flex-wrap items-center gap-3 rounded-lg border border-destructive/40 bg-destructive/5 px-3 py-2 text-sm" role="alert">
			<p class="flex-1">{m.avatar_controls_profile_failed({ error: store.profileError })}</p>
			<Button size="sm" variant="outline" onclick={() => store.loadProfile()}>{m.avatar_controls_retry()}</Button>
		</div>
	{/if}

	<div class="mt-4 grid items-start gap-4 @5xl:grid-cols-[minmax(0,1fr)_22rem]">
		<div class="grid min-w-0 gap-4">
			{#if store.loading}
				<div class="flex justify-center py-16"><Spinner class="size-6" /></div>
			{:else if !store.avatarId}
				<Card.Root>
					<Card.Header>
						<Card.Title>{m.avatar_controls_waiting()}</Card.Title>
						<Card.Description>{m.avatar_controls_waiting_help()}</Card.Description>
					</Card.Header>
				</Card.Root>
			{:else}
				<div class="flex flex-wrap items-center gap-2">
					<ClearableInput bind:value={search} placeholder={m.avatar_controls_search()} class="min-w-52 flex-1" />
					<ToggleGroup.Root type="single" variant="outline" aria-label={m.avatar_controls_kind()} bind:value={() => kind, (value) => (kind = (value || 'all') as ControlKind | 'all')}>
						<ToggleGroup.Item value="all" class="px-2.5">{m.avatar_controls_kind_all()}</ToggleGroup.Item>
						<ToggleGroup.Item value="bool" class="px-2.5">{m.avatar_controls_kind_bool()}</ToggleGroup.Item>
						<ToggleGroup.Item value="float" class="px-2.5">{m.avatar_controls_kind_float()}</ToggleGroup.Item>
						<ToggleGroup.Item value="int" class="px-2.5">{m.avatar_controls_kind_int()}</ToggleGroup.Item>
					</ToggleGroup.Root>
					<Button
						size="sm"
						variant={store.picking ? 'default' : 'outline'}
						disabled={!store.live && !store.picking}
						onclick={() => (store.picking ? store.stopPicking() : store.startPicking())}
					>
						<Crosshair class="size-4" />{store.picking ? m.avatar_controls_pick_stop() : m.avatar_controls_pick()}
					</Button>
				</div>

				{#if store.picking}
					<Card.Root size="sm" class="ring-2 ring-primary/50" data-testid="picked-controls">
						<Card.Header>
							<Card.Title>{m.avatar_controls_pick_title()}</Card.Title>
							<Card.Description>{m.avatar_controls_pick_help()}</Card.Description>
						</Card.Header>
						<div class="divide-y">
							{#each picked as control (control.key)}
								{@render row(control)}
							{:else}
								<p class="flex items-center justify-center gap-2 py-3 text-xs text-muted-foreground"><Spinner />{m.avatar_controls_pick_waiting()}</p>
							{/each}
						</div>
					</Card.Root>
				{/if}

				<div class="grid items-start gap-4 grid-cols-[repeat(auto-fill,minmax(min(100%,20rem),1fr))]">
					{#each groups as group (group.menu)}
						<Card.Root size="sm" class="gap-1">
							<Card.Header>
								<Card.Title class="flex items-center justify-between gap-2">
									<h2 class="truncate">{group.menu || m.avatar_controls_menu_other()}</h2>
									<span class="text-xs font-normal text-muted-foreground tabular-nums">{group.controls.length}</span>
								</Card.Title>
							</Card.Header>
							<div class="divide-y">
								{#each group.controls as control (control.key)}{@render row(control)}{/each}
							</div>
						</Card.Root>
					{:else}
						<p class="{EMPTY_STATE} text-sm col-span-full">{store.controls.length ? m.common_no_matching_records() : m.avatar_controls_none()}</p>
					{/each}
				</div>
			{/if}
		</div>

		<div class="grid min-w-0 gap-4">
			{#if store.avatarId}
				<Card.Root size="sm">
					<Card.Header>
						<Card.Title><h2>{m.avatar_controls_presets()}</h2></Card.Title>
						<Card.Action>
							<Button size="sm" variant="outline" disabled={!store.live || !store.profile || !store.controls.length} onclick={() => (preset = { avatarId: store.avatarId })}>
								<Plus class="size-4" />{m.avatar_controls_preset_new()}
							</Button>
						</Card.Action>
					</Card.Header>
					<ul class="divide-y">
						{#each presets as item (item.name)}
							<li class="flex items-center gap-1 px-3 py-2">
								<div class="min-w-0 flex-1">
									<p class="flex items-center gap-1.5">
										<span class="truncate font-medium">{item.name}</span>
										{#if item.active}<Badge variant="secondary">{m.avatar_controls_preset_active()}</Badge>{/if}
									</p>
									<p class="text-xs text-muted-foreground">
										{item.missing.length ? m.avatar_controls_preset_missing({ count: item.missing.length }) : m.avatar_controls_preset_count({ count: Object.keys(item.values).length })}
									</p>
								</div>
								<!-- The PC refuses a preset with a parameter the avatar lacks as a whole, so it is not offered. -->
								<Button size="sm" disabled={!store.live || item.missing.length > 0 || store.applying > 0} aria-label={m.avatar_controls_preset_apply_named({ name: item.name })} onclick={() => applyPreset(item)}>
									{m.avatar_controls_preset_apply()}
								</Button>
								<Button size="icon-sm" variant="ghost" class="rounded-full" disabled={!store.live} aria-label={m.avatar_controls_preset_update({ name: item.name })} onclick={() => (preset = { avatarId: store.avatarId, replacing: item.name })}>
									<Pencil class="size-4" />
								</Button>
								<Button size="icon-sm" variant="ghost" class="rounded-full text-destructive" aria-label={m.avatar_controls_preset_delete({ name: item.name })} onclick={() => (deleting = item.name)}>
									<Trash2 class="size-4" />
								</Button>
							</li>
						{:else}
							<li class="px-3 py-2 text-xs text-muted-foreground">{m.avatar_controls_presets_empty()}</li>
						{/each}
					</ul>
				</Card.Root>
			{/if}

			<Card.Root size="sm">
				<Card.Header>
					<Card.Title><h2>{m.avatar_controls_diagnostics()}</h2></Card.Title>
					<Card.Description>{m.avatar_controls_diagnostics_help()}</Card.Description>
				</Card.Header>
				<ol class="mx-4 max-h-96 overflow-y-auto" data-testid="control-diagnostics">
					{#each store.diagnostics as entry, index (index)}
						<li class="relative ml-1 border-l pb-3 pl-4 last:pb-0">
							<span class="absolute top-1 -left-1 size-2 rounded-full bg-primary" aria-hidden="true"></span>
							<p class="flex items-baseline gap-2 text-xs">
								<span class="font-medium">{entry.stage}</span>
								<time class="text-muted-foreground tabular-nums" datetime={entry.at} title={formatDate(entry.at)}>{formatDateFilter(entry.at, 'time')}</time>
							</p>
							<p class="text-sm break-words">{entry.message}</p>
						</li>
					{:else}
						<li class="text-xs text-muted-foreground">{m.avatar_controls_diagnostics_empty()}</li>
					{/each}
				</ol>
			</Card.Root>
		</div>
	</div>
</div>

<Dialog.Root bind:open={() => editOpen, (open) => !open && (editing = null)}>
	<Dialog.Content>
		{#if editing && store.profile}
			<Dialog.Header>
				<Dialog.Title>{m.avatar_controls_edit_title()}</Dialog.Title>
				<Dialog.Description class="break-all">{editing.control.label} · {editing.control.key}</Dialog.Description>
			</Dialog.Header>
			<AvatarControlForm
				control={editing.control}
				controls={editing.controls}
				profile={store.profile}
				avatarId={editing.avatarId}
				saving={store.saving}
				onsave={saveEdit}
				oncancel={() => (editing = null)}
			/>
		{/if}
	</Dialog.Content>
</Dialog.Root>

<Dialog.Root bind:open={() => presetOpen, (open) => !open && (preset = null)}>
	<Dialog.Content>
		{#if preset && store.profile}
			<Dialog.Header>
				<Dialog.Title>{preset.replacing === undefined ? m.avatar_controls_preset_new() : m.avatar_controls_preset_update({ name: preset.replacing })}</Dialog.Title>
				<Dialog.Description>{m.avatar_controls_preset_help()}</Dialog.Description>
			</Dialog.Header>
			<AvatarPresetForm
				controls={store.controls}
				profile={store.profile}
				avatarId={preset.avatarId}
				replacing={preset.replacing}
				saving={store.saving}
				onsave={savePreset}
				oncancel={() => (preset = null)}
			/>
		{/if}
	</Dialog.Content>
</Dialog.Root>

<Dialog.Root bind:open={() => deleting !== null, (open) => !open && (deleting = null)}>
	<Dialog.Content>
		<Dialog.Header>
			<Dialog.Title>{m.avatar_controls_preset_delete_title()}</Dialog.Title>
			<Dialog.Description>{m.avatar_controls_preset_delete_help({ name: deleting ?? '' })}</Dialog.Description>
		</Dialog.Header>
		<Dialog.Footer>
			<Button variant="secondary" onclick={() => (deleting = null)}>{m.common_actions_cancel()}</Button>
			<Button variant="destructive" disabled={store.saving} onclick={() => deleting !== null && deletePreset(deleting)}>{m.common_actions_delete()}</Button>
		</Dialog.Footer>
	</Dialog.Content>
</Dialog.Root>
