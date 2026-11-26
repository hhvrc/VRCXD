import { goto } from '$app/navigation';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { directAccess } from '#lib/nav/direct-access.svelte.js';
import { quickSearch } from '#lib/nav/quick-search.svelte.js';
import { dispatchShortcut, focusKind, type FocusTarget, type PendingSequence, type ShortcutAction } from '#lib/nav/shortcuts.js';
import { refreshCustomCss } from '#lib/settings/appearance.svelte.js';
import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';

// The page's one key listener: it asks the dispatcher (shortcuts.ts) what a press means and does
// it. The original has no option to turn its keys off; here they share the keyboard with the
// browser's, so there is one, kept per browser like the other interface settings. The name is the
// port's own, there being no original config key for it.
const ENABLED_KEY = 'VRCXD_keyboardShortcuts';

export const isMac = typeof navigator !== 'undefined' && /mac/i.test(navigator.platform);

class KeyboardShortcuts {
	#enabled = $state(readSetting<unknown>(ENABLED_KEY, true) !== false);
	/** The shortcuts dialog. */
	open = $state(false);
	#pending: PendingSequence | undefined;

	get enabled(): boolean {
		return this.#enabled;
	}

	set enabled(value: boolean) {
		this.#enabled = value;
		this.#pending = undefined;
		storeSetting(ENABLED_KEY, value);
	}

	/** For the window's keydown. */
	onKeydown = (event: KeyboardEvent) => {
		// Before the VRChat login there is nothing to search or go to.
		if (!vrchatAuth.ownerUserId) return;
		const target = (event.target instanceof Element ? event.target : document.activeElement) as FocusTarget | null;
		// A key something on the page has already handled is that thing's, as a key in a dialog is the
		// dialog's. The Ctrl and Cmd bindings still fire: the quick search's own list handles Ctrl+K
		// too, and the original closes the dialog on it all the same.
		const focus = event.defaultPrevented ? 'overlay' : focusKind(target);
		const { shortcut, pending } = dispatchShortcut(event, { enabled: this.#enabled, focus, mac: isMac, now: Date.now(), pending: this.#pending });
		this.#pending = pending;
		if (!shortcut) return;
		event.preventDefault();
		this.run(shortcut.action);
	};

	run(action: ShortcutAction) {
		switch (action.type) {
			case 'quick-search':
				// As the original's Ctrl+K: the same key closes it.
				if (quickSearch.open) quickSearch.open = false;
				else quickSearch.show();
				break;
			case 'direct-access':
				void directAccess.paste();
				break;
			case 'show-shortcuts':
				this.open = true;
				break;
			case 'refresh-custom-css':
				refreshCustomCss();
				break;
			case 'goto':
				void goto(action.href);
				break;
		}
	}
}

export const keyboardShortcuts = new KeyboardShortcuts();
