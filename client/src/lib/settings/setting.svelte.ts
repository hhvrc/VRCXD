import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';

/**
 * One per-browser setting under its storage name: read once, kept as state, written back on every
 * change. `normalize` turns what is stored (by this client, an older build or the original) into a
 * value the setting can hold; it runs on read and on every write.
 */
export class Setting<T> {
	#value: T = $state() as T;
	readonly key: string;
	readonly #normalize: (value: unknown) => T;
	readonly #fallback: T;

	constructor(key: string, fallback: T, normalize: (value: unknown) => T = (value) => value as T) {
		this.key = key;
		this.#normalize = normalize;
		this.#fallback = fallback;
		this.#value = normalize(readSetting<unknown>(key, fallback));
	}

	get value(): T {
		return this.#value;
	}

	set value(next: T) {
		this.#value = this.#normalize(next);
		storeSetting(this.key, this.#value);
	}

	/** Reads the stored value again, for a change made in another tab. */
	reload() {
		this.#value = this.#normalize(readSetting<unknown>(this.key, this.#fallback));
	}
}
