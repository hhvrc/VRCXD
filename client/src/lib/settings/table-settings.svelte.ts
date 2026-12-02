import { browser } from '$app/env';
import { appearance } from '#lib/settings/appearance.svelte.js';
import { Setting } from '#lib/settings/setting.svelte.js';

// The table options from the original's appearance store, under the same storage names, and the
// Shift key that turns a table's delete button into an immediate delete (uiStore.shiftHeld).

class TableSettings {
	#pageSize = new Setting('VRCX_tablePageSize', 20);
	#striped = new Setting('VRCX_dataTableStriped', false);
	#hideUnfriends = new Setting('VRCX_hideUnfriends', false);
	#randomUserColours = new Setting('VRCX_randomUserColours', false);
	/** The page sizes tables offer (Settings > Interface > Table Page Sizes). */
	get pageSizes() {
		return appearance.tablePageSizes.value;
	}

	/** The page size a table starts at until it has its own, saved under vrcx:table:<key>. */
	get pageSize() {
		// The original moves the page size onto the first offered one when it is no longer offered.
		const sizes = appearance.tablePageSizes.value;
		return sizes.includes(this.#pageSize.value) ? this.#pageSize.value : sizes[0];
	}
	set pageSize(value: number) {
		this.#pageSize.value = value;
	}
	get striped() {
		return this.#striped.value;
	}
	set striped(value: boolean) {
		this.#striped.value = value;
	}
	get randomUserColours() {
		return this.#randomUserColours.value;
	}
	set randomUserColours(value: boolean) {
		this.#randomUserColours.value = value;
	}
	get hideUnfriends() {
		return this.#hideUnfriends.value;
	}
	set hideUnfriends(value: boolean) {
		this.#hideUnfriends.value = value;
	}
}

export const tableSettings = new TableSettings();

class ShiftKey {
	held = $state(false);
}

export const shiftKey = new ShiftKey();

if (browser) {
	window.addEventListener('keydown', (event) => shiftKey.held = event.shiftKey);
	window.addEventListener('keyup', (event) => shiftKey.held = event.shiftKey);
	window.addEventListener('blur', () => shiftKey.held = false);
}
