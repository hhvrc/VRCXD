<script lang="ts">
	import { goto } from '$app/navigation';
	import { onDestroy } from 'svelte';
	import type { Avatar } from '#lib/api/types.js';
	import { ownPath, vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import { MyAvatarEditor } from '#lib/avatars/my-avatar-editor.svelte.js';
	import ContentImageUpload from '#lib/components/details/content-image-upload.svelte';
	import SetAvatarStylesDialog from '#lib/components/details/set-avatar-styles-dialog.svelte';
	import { showSetAvatarTagsDialog } from '#lib/content/set-avatar-tags.svelte.js';
	import { toastError } from '#lib/helpers/feedback.js';
	import { m } from '#lib/paraglide/messages.js';

	let { onsaved }: { onsaved: () => void } = $props();
	const editor = new MyAvatarEditor(() => vrchatAuth.ownerUserId);
	let imageUpload = $state<ContentImageUpload>();
	onDestroy(() => editor.cancel());

	export function edit(action: 'changeTags' | 'changeStyles' | 'changeImage', avatar: Avatar) {
		if (action === 'changeTags') {
			editor.cancel();
			showSetAvatarTagsDialog(avatar, goto);
		} else if (action === 'changeStyles') {
			void editor.styles(avatar.id).catch(toastError);
		} else {
			editor.image(avatar);
			imageUpload?.pick();
		}
	}
</script>

{#if editor.stylesAvatar}
	<SetAvatarStylesDialog bind:open={() => !!editor.stylesAvatar, (open) => { if (!open) editor.cancel(); }} path={editor.path} stylesPath={ownPath('/avatar-styles')} styles={editor.stylesAvatar.styles} tags={editor.stylesAvatar.tags ?? []} {onsaved} />
{/if}
<ContentImageUpload bind:this={imageUpload} path={editor.path} imageUrl={editor.imageUrl} title={m.dialog_change_content_image_avatar()} onuploaded={onsaved} />
