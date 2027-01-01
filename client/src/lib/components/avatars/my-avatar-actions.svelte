<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import type { OwnAvatar } from '#lib/api/types.js';
	import type { AvatarAction } from './my-avatar-card.svelte';
	import * as ContextMenu from '#lib/components/ui/context-menu/index.js';
	import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.js';
	import Check from '@lucide/svelte/icons/check';
	import Eye from '@lucide/svelte/icons/eye';
	import ImageIcon from '@lucide/svelte/icons/image';
	import Pencil from '@lucide/svelte/icons/pencil';
	import RefreshCw from '@lucide/svelte/icons/refresh-cw';
	import Tag from '@lucide/svelte/icons/tag';
	import SlidersHorizontal from '@lucide/svelte/icons/sliders-horizontal';
	import UserIcon from '@lucide/svelte/icons/user';

	let { item, onaction, dropdown = false }: {
		item: OwnAvatar;
		onaction: (action: AvatarAction, item: OwnAvatar) => void;
		dropdown?: boolean;
	} = $props();

	const Item = $derived(dropdown ? DropdownMenu.Item : ContextMenu.Item);
	const Divider = $derived(dropdown ? DropdownMenu.Separator : ContextMenu.Separator);
</script>

<Item onSelect={() => onaction('details', item)}><Eye class="size-4" />{m.dialog_avatar_actions_view_details()}</Item>
<Item disabled={item.isCurrent} onSelect={() => onaction('wear', item)}><Check class="size-4" />{m.dialog_avatar_actions_select()}</Item>
{#if item.isCurrent}<Item onSelect={() => onaction('controls', item)}><SlidersHorizontal class="size-4" />{m.avatar_controls_open()}</Item>{/if}
<Divider />
<Item onSelect={() => onaction('manageTags', item)}><Tag class="size-4" />{m.dialog_avatar_actions_manage_tags()}</Item>
<Divider />
<Item onSelect={() => onaction(item.avatar.releaseStatus === 'public' ? 'makePrivate' : 'makePublic', item)}>
	<UserIcon class="size-4" />{item.avatar.releaseStatus === 'public' ? m.dialog_avatar_actions_make_private() : m.dialog_avatar_actions_make_public()}
</Item>
<Item onSelect={() => onaction('rename', item)}><Pencil class="size-4" />{m.dialog_avatar_actions_rename()}</Item>
<Item onSelect={() => onaction('changeDescription', item)}><Pencil class="size-4" />{m.dialog_avatar_actions_change_description()}</Item>
<Item onSelect={() => onaction('changeTags', item)}><Pencil class="size-4" />{m.dialog_avatar_actions_change_content_tags()}</Item>
<Item onSelect={() => onaction('changeStyles', item)}><Pencil class="size-4" />{m.dialog_avatar_actions_change_styles_author_tags()}</Item>
<Item onSelect={() => onaction('changeImage', item)}><ImageIcon class="size-4" />{m.dialog_avatar_actions_change_image()}</Item>
<Item onSelect={() => onaction('createImpostor', item)}><RefreshCw class="size-4" />{m.dialog_avatar_actions_create_impostor()}</Item>
