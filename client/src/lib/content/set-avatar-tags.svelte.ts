import { userDialog } from '#lib/people/user-dialog.svelte.js';

// The original's tools store for this dialog (src/stores/tools.js: `setAvatarTags`,
// `setAvatarTagsAvatarId`, openSetAvatarTagsDialog and closeSetAvatarTagsDialog). The Tools page
// hosts the dialog; this says whether it is open and which avatar it opens with.
class SetAvatarTagsDialogState {
	open = $state(false);
	/** The avatar the dialog opens with selected, or '' when it was opened from Tools. */
	avatarId = $state('');
	/**
	 * That avatar's tags, which fill the checkboxes and the custom tags. The original reads them
	 * from its avatar cache; here the avatar pop-up that asks has them.
	 */
	tags = $state<string[]>([]);

	show(avatarId = '', tags: string[] = []): void {
		this.avatarId = avatarId;
		this.tags = tags;
		this.open = true;
	}

	close(): void {
		this.open = false;
		this.avatarId = '';
		this.tags = [];
	}
}

export const setAvatarTagsDialog = new SetAvatarTagsDialogState();

/**
 * The avatar pop-up's Change Content Tags, as the original's showSetAvatarTagsDialog since the
 * dialog moved to Tools: close the main pop-up, go to Tools, and open the dialog there with this
 * avatar selected. `go` is SvelteKit's goto.
 */
export function showSetAvatarTagsDialog(avatar: { id: string; tags?: string[] | null }, go: (path: string) => unknown): void {
	userDialog.close();
	go('/tools');
	setAvatarTagsDialog.show(avatar.id, avatar.tags ?? []);
}
