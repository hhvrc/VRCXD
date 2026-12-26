<script lang="ts">
	import { ApiError } from '#lib/api/client.js';
	import { m } from '#lib/paraglide/messages.js';
	import { toast } from 'svelte-sonner';
	import ImageOff from '@lucide/svelte/icons/image-off';
	import Lock from '@lucide/svelte/icons/lock';
	import RefreshCw from '@lucide/svelte/icons/refresh-cw';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import EmojiImage from '#lib/components/tools/emoji-image.svelte';
	import { imageSrc } from '#lib/api/links.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { readRegistryKey, setRegistryKey } from '#lib/agent/agent.js';
	import { agentCan, desktop } from '#lib/agent/desktop.svelte.js';
	import type { InventoryImage } from '#lib/content/inventory.js';
	import {
		GROUP_COUNT,
		INNER_RADIUS,
		MAX_SLOTS_PER_GROUP,
		RING_SIZE,
		SLOT_SIZE,
		applyDrop,
		canSaveGroups,
		createDefaultGroups,
		groupKey,
		parseGroup,
		renameGroup,
		ringSlots,
		segmentPath,
		writeGroups,
		type DragSource,
		type DropTarget,
		type SlotGroup,
		type SlotKind
	} from '#lib/content/item-slots.js';

	// The original's ItemSlotsDialog (upstream 71e5dce7): VRChat's three custom emoji or sticker
	// groups for its radial menu, each a ring of up to nine around a centre, filled by dragging from
	// the user's own and VRChat's items below. VRChat keeps them in its registry on the PC, so the
	// agent reads and writes them, and only while the game is closed (it would overwrite them). The
	// original uses dnd-kit; this uses the browser's own drag and drop, with the same rules
	// (`applyDrop`): drop on a slot to replace it, on the centre to add, outside to remove.
	let { open = $bindable(false), kind, items, onrefresh }: { open?: boolean; kind: SlotKind; items: InventoryImage[]; onrefresh: () => Promise<void> } = $props();

	let groups = $state<SlotGroup[]>(createDefaultGroups());
	let dirty = $state(false);
	let loading = $state(false);
	let dragging: DragSource | null = null;
	let dropped = false;
	let hovered = $state('');

	const text = $derived(
		kind === 'emoji'
			? {
					header: m.dialog_gallery_icons_emoji_slots_header(),
					save: m.dialog_gallery_icons_emoji_slots_save(),
					locked: m.dialog_gallery_icons_emoji_slots_game_running_locked(),
					yours: m.dialog_gallery_icons_emoji_slots_your_items(),
					vrchat: m.dialog_gallery_icons_emoji_slots_vrchat_items(),
					overLimit: m.dialog_gallery_icons_emoji_slots_over_limit(),
					saved: m.dialog_gallery_icons_emoji_slots_saved(),
					failed: m.dialog_gallery_icons_emoji_slots_save_failed(),
					unknown: m.dialog_gallery_icons_emoji_slots_unknown_item()
				}
			: {
					header: m.dialog_gallery_icons_sticker_slots_header(),
					save: m.dialog_gallery_icons_sticker_slots_save(),
					locked: m.dialog_gallery_icons_sticker_slots_game_running_locked(),
					yours: m.dialog_gallery_icons_sticker_slots_your_items(),
					vrchat: m.dialog_gallery_icons_sticker_slots_vrchat_items(),
					overLimit: m.dialog_gallery_icons_sticker_slots_over_limit(),
					saved: m.dialog_gallery_icons_sticker_slots_saved(),
					failed: m.dialog_gallery_icons_sticker_slots_save_failed(),
					unknown: m.dialog_gallery_icons_sticker_slots_unknown_item()
				}
	);

	const hasAgent = $derived(agentCan('registry'));
	const locked = $derived(!hasAgent || desktop.gameRunning);
	const byId = $derived(new Map(items.map((item) => [item.id, item])));
	const sections = $derived(
		[
			{ key: 'ugc', label: text.yours, items: items.filter((item) => item.isUgc) },
			{ key: 'vrc', label: text.vrchat, items: items.filter((item) => !item.isUgc) }
		].filter((section) => section.items.length)
	);
	const canSave = $derived(hasAgent && canSaveGroups(groups, dirty, desktop.gameRunning));

	let openedFor = '';
	let generation = 0;
	$effect(() => {
		const key = open && hasAgent ? `${kind}:${vrchatAuth.ownerUserId}:${desktop.clientId}` : '';
		if (key === openedFor) return;
		openedFor = key;
		generation++;
		loading = false;
		groups = createDefaultGroups();
		dirty = false;
		dragging = null;
		if (key) void reload(false);
	});

	// The original reloads the groups when the game closes while the dialog is open: the game may
	// have changed them.
	let wasRunning = false;
	$effect(() => {
		const running = desktop.gameRunning;
		if (wasRunning && !running && open) void loadGroups();
		wasRunning = running;
	});

	async function loadGroups() {
		const owner = vrchatAuth.ownerUserId;
		if (!owner || !agentCan('registry')) return;
		const selected = kind;
		const started = generation;
		const pc = desktop.clientId;
		const values = await Promise.all(Array.from({ length: GROUP_COUNT }, (_, i) => readRegistryKey(groupKey(owner, kind, i))));
		if (started !== generation || pc !== desktop.clientId || !open || owner !== vrchatAuth.ownerUserId || selected !== kind || !agentCan('registry')) return;
		groups = values.map(parseGroup);
		dirty = false;
	}

	async function reload(refreshItems: boolean) {
		const started = generation;
		loading = true;
		try {
			await Promise.all([loadGroups(), refreshItems || !items.length ? onrefresh() : null]);
		} catch (err) {
			toast.error(ApiError.from(err).message);
		} finally {
			if (started === generation) loading = false;
		}
	}

	function update(next: SlotGroup[] | null): boolean {
		if (!next) return false;
		groups = next;
		dirty = true;
		return true;
	}

	function dragStart(e: DragEvent, source: DragSource) {
		if (locked) {
			e.preventDefault();
			return;
		}
		dragging = source;
		dropped = false;
		e.dataTransfer?.setData('text/plain', 'itemId' in source ? source.itemId : `${source.group}:${source.index}`);
		if (e.dataTransfer) e.dataTransfer.effectAllowed = 'move';
	}

	function dragOver(e: DragEvent, id: string) {
		if (!dragging || locked) return;
		e.preventDefault();
		if (e.dataTransfer) e.dataTransfer.dropEffect = 'move';
		hovered = id;
	}

	function drop(e: DragEvent, target: DropTarget) {
		e.preventDefault();
		hovered = '';
		if (!dragging || locked) return;
		dropped = true;
		update(applyDrop(groups, dragging, target));
	}

	/** A slot let go of anywhere but a slot or a centre leaves its group, as the original's drop on nothing. */
	function dragEnd() {
		const source = dragging;
		dragging = null;
		hovered = '';
		if (source && !dropped && !locked) update(applyDrop(groups, source, null));
	}

	async function save() {
		const owner = vrchatAuth.ownerUserId;
		if (!owner) return;
		if (locked) {
			toast.error(text.locked);
			return;
		}
		try {
			const started = generation;
			const pc = desktop.clientId;
			const selected = kind;
			const current = () => open && started === generation && pc === desktop.clientId && owner === vrchatAuth.ownerUserId && selected === kind && !locked;
			if (!(await writeGroups(owner, kind, groups, current, setRegistryKey))) {
				toast.error(text.failed);
				return;
			}
			dirty = false;
			open = false;
			toast.success(text.saved);
		} catch {
			toast.error(text.failed);
		}
	}

	const center = RING_SIZE / 2;
	const centerSize = (INNER_RADIUS - 4) * 2;
</script>

{#snippet itemImage(entry: InventoryImage | undefined, size?: number)}
	{#if entry?.imageUrl}
		{#if kind === 'emoji' || entry.frames}
			<EmojiImage url={imageSrc(entry.imageUrl) ?? entry.imageUrl} frames={entry.frames} fps={entry.framesOverTime} loopStyle={entry.loopStyle} {size} class="pointer-events-none rounded" />
		{:else}
			<img src={imageSrc(entry.imageUrl)} alt="" loading="lazy" draggable="false" class="pointer-events-none size-full rounded object-cover" />
		{/if}
	{:else}
		<div class="flex size-full items-center justify-center text-muted-foreground"><ImageOff class="size-5" /></div>
	{/if}
{/snippet}

<Dialog.Root bind:open>
	<Dialog.Content class="flex max-h-[85vh] flex-col sm:max-w-4xl" showCloseButton={false} onOpenAutoFocus={(e) => e.preventDefault()}>
		<Dialog.Header><Dialog.Title>{text.header}</Dialog.Title></Dialog.Header>

		<div class="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto" role="presentation" ondragover={(e) => dragging && e.preventDefault()}>
			{#if !hasAgent}
				<p class="flex items-center gap-2 rounded-md border border-amber-500/50 bg-amber-500/10 p-2 text-sm"><Lock class="size-4" />{m.dialog_gallery_icons_slots_no_agent()}</p>
			{:else if desktop.gameRunning}
				<p class="flex items-center gap-2 rounded-md border border-amber-500/50 bg-amber-500/10 p-2 text-sm"><Lock class="size-4" />{text.locked}</p>
			{/if}

			<div class="flex flex-wrap justify-center gap-6">
				{#each groups as group, g (g)}
					{@const overLimit = group.ids.length > MAX_SLOTS_PER_GROUP}
					<div class="flex flex-col items-center gap-2" data-testid="slot-group">
						<Input value={group.name} disabled={locked} class="h-8 w-40 text-center text-sm" oninput={(e) => update(renameGroup(groups, g, e.currentTarget.value))} />
						<div class="relative" style:width="{RING_SIZE}px" style:height="{RING_SIZE}px">
							<svg class="pointer-events-none absolute inset-0 size-full" viewBox="0 0 {RING_SIZE} {RING_SIZE}">
								<path d={segmentPath(0, group.ids.length + 1)} class="fill-muted/50 stroke-background stroke-2" fill-rule="evenodd" />
								{#each ringSlots(group) as slot (slot.id)}
									{@const id = `slot:${g}:${slot.index}`}
									<path
										d={slot.path}
										role="presentation"
										class={['pointer-events-auto stroke-background stroke-2 transition-colors', hovered === id ? 'fill-primary/30' : 'fill-muted', !locked && 'hover:fill-primary/15']}
										ondragover={(e) => dragOver(e, id)}
										ondragleave={() => hovered === id && (hovered = '')}
										ondrop={(e) => drop(e, { group: g, index: slot.index })}
									>
										<title>{byId.get(slot.id)?.name ?? text.unknown}</title>
									</path>
								{/each}
							</svg>
							{#each ringSlots(group) as slot (slot.id)}
								{@const id = `slot:${g}:${slot.index}`}
								<div
									role="listitem"
									draggable={!locked}
									title={byId.get(slot.id)?.name ?? text.unknown}
									class={['absolute select-none', locked ? 'opacity-60' : 'cursor-grab active:cursor-grabbing']}
									style:left="{slot.x - SLOT_SIZE / 2}px"
									style:top="{slot.y - SLOT_SIZE / 2}px"
									style:width="{SLOT_SIZE}px"
									style:height="{SLOT_SIZE}px"
									data-testid="slot"
									ondragstart={(e) => dragStart(e, { group: g, index: slot.index })}
									ondragend={dragEnd}
									ondragover={(e) => dragOver(e, id)}
									ondrop={(e) => drop(e, { group: g, index: slot.index })}
								>
									{@render itemImage(byId.get(slot.id), SLOT_SIZE)}
								</div>
							{/each}
							<div
								role="presentation"
								class={['absolute flex flex-col items-center justify-center rounded-full', hovered === `center:${g}` && 'bg-primary/20']}
								style:left="{center - centerSize / 2}px"
								style:top="{center - centerSize / 2}px"
								style:width="{centerSize}px"
								style:height="{centerSize}px"
								data-testid="slot-center"
								ondragover={(e) => dragOver(e, `center:${g}`)}
								ondragleave={() => hovered === `center:${g}` && (hovered = '')}
								ondrop={(e) => drop(e, { group: g })}
							>
								<span class={['text-sm', overLimit ? 'text-destructive' : 'text-muted-foreground']}>{group.ids.length}/{MAX_SLOTS_PER_GROUP}</span>
							</div>
						</div>
						{#if overLimit}<span class="text-xs text-destructive">{text.overLimit}</span>{/if}
					</div>
				{/each}
			</div>

			{#each sections as section (section.key)}
				<div class="flex flex-col gap-2">
					<span class="text-sm font-medium">{section.label}</span>
					<div class="grid gap-2" style="grid-template-columns: repeat(auto-fill, minmax(64px, 1fr))">
						{#each section.items as item (item.id)}
							<div
								role="listitem"
								draggable={!locked}
								title={item.name}
								class={['flex aspect-square items-center justify-center rounded-md border p-1 select-none', locked ? 'opacity-60' : 'cursor-grab hover:bg-accent active:cursor-grabbing']}
								data-testid="slot-palette-item"
								ondragstart={(e) => dragStart(e, { itemId: item.id })}
								ondragend={dragEnd}
							>
								{@render itemImage(item)}
							</div>
						{/each}
					</div>
				</div>
			{/each}
		</div>

		<Dialog.Footer>
			<Button variant="outline" size="sm" class="sm:mr-auto" disabled={loading} onclick={() => reload(true)}><RefreshCw class={['size-4', loading && 'animate-spin']} />{m.common_actions_refresh()}</Button>
			<Button variant="secondary" size="sm" onclick={() => (open = false)}>{m.common_actions_cancel()}</Button>
			<Button size="sm" disabled={!canSave} onclick={save}>{text.save}</Button>
		</Dialog.Footer>
	</Dialog.Content>
</Dialog.Root>
