<script lang="ts">
	import InviteMessageDialog from '#lib/components/invite/invite-message-dialog.svelte';
	import { m } from '#lib/paraglide/messages.js';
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
		// Closed by an account switch while its message was being saved: nothing is sent, so it must not say it was.
		if (!row) throw new Error(m.dialog_info_push_expired());
		await replyToInvite(row, slot, photo);
		if (target !== row) return;
		target = undefined;
		onsent(row.id);
	}
</script>

<InviteMessageDialog bind:open={() => !!target, (open) => { if (!open) target = undefined; }} {type} {send} />
