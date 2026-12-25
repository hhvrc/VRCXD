// Both settings endpoints replace the whole form. Reapply only outstanding edits to
// the last confirmed response so a failed edit cannot ride along with the next PUT.
export class PendingEdits<T> {
	private pending: ((value: T) => T)[] = [];
	private tail = Promise.resolve();

	constructor(private confirmed: T, private current: () => boolean, private show: (value: T) => void) {}

	private render() {
		if (this.current()) this.show(this.pending.reduce((state, edit) => edit(state), this.confirmed));
	}

	save(edit: (value: T) => T, send: (value: T) => Promise<T>, failed: (err: unknown) => void): Promise<boolean> {
		this.pending.push(edit);
		this.render();
		const result = this.tail.then(async () => {
			try {
				if (!this.current()) return false;
				this.confirmed = await send(edit(this.confirmed));
				return this.current();
			} catch (err) {
				if (this.current()) failed(err);
				return false;
			} finally {
				this.pending.shift();
				this.render();
			}
		});
		this.tail = result.then(() => {});
		return result;
	}

	settled() { return this.tail; }
}
