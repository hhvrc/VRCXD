<script lang="ts">
	import InviteMessageDialog from '#lib/components/invite/invite-message-dialog.svelte';
	import type { Notification } from '#lib/api/types.js';
	import { replyToInvite } from '#lib/notifications/notifications-api.js';

	// Answering an invite or invite request from a notification: the message picker with the
	// notification's id, which the answer hides once sent.
	let {
		target = $bindable(),
		type,
		onsent
	}: {
		target?: Notification;
		type: 'response' | 'requestResponse';
		onsent: (id: string) => void;
	} = $props();

	async function send(slot: number, photo: Blob | null) {
		const row = target;
		if (!row) return;
		await replyToInvite(row, slot, photo);
		if (target !== row) return;
		target = undefined;
		onsent(row.id);
	}
</script>

<InviteMessageDialog bind:open={() => !!target, (open) => { if (!open) target = undefined; }} {type} {send} />
