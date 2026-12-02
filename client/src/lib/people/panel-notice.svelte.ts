import { ApiError } from '#lib/api/client.js';

// The sidebar panels' notice: the line at the foot of the Friends and Groups panels that says an
// action from a context menu was done, or why it failed, for three seconds. The original says these
// with a toast (FriendsSidebar's toast.success); the port keeps them in the panel.
export class PanelNotice {
	text = $state('');
	#timer: ReturnType<typeof setTimeout> | undefined;

	/** Shows text for three seconds; a newer notice replaces it and gets its own three seconds. */
	say(text: string) {
		clearTimeout(this.#timer);
		this.text = text;
		this.#timer = setTimeout(() => (this.text = ''), 3000);
	}

	/** Runs work, then says done or the error. */
	async act(work: () => Promise<unknown>, done: string) {
		try {
			await work();
			this.say(done);
		} catch (err) {
			this.say(ApiError.from(err).message);
		}
	}
}
