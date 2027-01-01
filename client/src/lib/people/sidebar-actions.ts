import { toast } from 'svelte-sonner';
import { m } from '#lib/paraglide/messages.js';
import { toastError } from '#lib/helpers/feedback.js';

// What the Friends and Groups panels' context-menu actions say, with the app's toast as the
// original's FriendsSidebar and GroupsSidebar say it: toast.success with the original's words once
// the request is done. The original leaves a failure to its request layer, which shows the error in
// a toast; here that is toastError with the server's or the browser's words.
export type SidebarAction = 'status' | 'requestInvite' | 'invite' | 'selfInvite' | 'boop';

const done: Record<SidebarAction, () => string> = {
	// "Status updated" is English in the original too (changeStatus, setStatusFromHistory, applyStatusPreset).
	status: () => m.side_panel_status_updated(),
	requestInvite: () => m.message_user_request_invite_sent(),
	invite: () => m.message_invite_sent(),
	selfInvite: () => m.message_invite_self_sent(),
	// The original's SendBoopDialog says nothing once sent; the port's other boop menus say "Boop
	// sent", and the sidebar's says the same.
	boop: () => m.message_boop_sent()
};

/** The success toast's text for an action. */
export function sidebarActionDone(action: SidebarAction): string {
	return done[action]();
}

/** Runs an action's request, then toasts that it was done or why it failed. */
export async function runSidebarAction(action: SidebarAction, work: () => Promise<unknown>): Promise<boolean> {
	try {
		await work();
	} catch (err) {
		toastError(err);
		return false;
	}
	toast.success(sidebarActionDone(action));
	return true;
}
