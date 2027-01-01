import { m } from '#lib/paraglide/messages.js';

// The keyboard shortcuts: one table, read by the dispatcher that acts on a key press and by the
// dialog that lists them, so the list cannot say something the keys do not do.
//
// The original binds its keys in several places (stores/ui.js: Ctrl+R, Ctrl+D, Ctrl+Shift+I,
// Alt+Shift+R; views/Sidebar/Sidebar.vue: Ctrl+K) and has no list of them. Its Ctrl+K, Ctrl+D and
// Alt+Shift+R are kept. Its Ctrl+R (reload) and Ctrl+Shift+I (developer tools) are the browser's
// own keys here and do the same thing there, so nothing binds them. The single keys and the
// "g, then a key" sequences are the port's: a browser tab has no menu bar to reach the pages from.

/** One key of a binding. `key` is `KeyboardEvent.key` in lower case; `code` is matched instead where a modifier changes what the key types. */
export type ShortcutKey = {
	key: string;
	code?: string;
	/** `primary` is Cmd on a Mac and Ctrl elsewhere; `either` takes both on every platform, as the original's Ctrl+K does. */
	mod?: 'primary' | 'either';
	alt?: boolean;
	shift?: boolean;
};

/** One key, or two pressed one after the other. */
export type ShortcutBinding = ShortcutKey[];

export type ShortcutAction =
	| { type: 'quick-search' }
	| { type: 'direct-access' }
	| { type: 'show-shortcuts' }
	| { type: 'refresh-custom-css' }
	| { type: 'goto'; href: string };

export type ShortcutGroup = 'general' | 'navigation';

export type Shortcut = {
	id: string;
	group: ShortcutGroup;
	label: string;
	bindings: ShortcutBinding[];
	action: ShortcutAction;
};

/** How long the second key of a sequence may take. */
export const SEQUENCE_TIMEOUT_MS = 1000;

const page = (id: string, second: string, href: string, label: () => string): Shortcut => ({
	id,
	group: 'navigation',
	get label() {
		return label();
	},
	bindings: [[{ key: 'g' }, { key: second }]],
	action: { type: 'goto', href }
});

export const SHORTCUTS: Shortcut[] = [
	{
		id: 'quick-search',
		group: 'general',
		get label() { return m.onboarding_welcome_features_quick_search_title(); },
		// Ctrl+K is the original's; "/" is the usual key for a page's search.
		bindings: [[{ key: 'k', mod: 'either' }], [{ key: '/' }]],
		action: { type: 'quick-search' }
	},
	{
		id: 'direct-access',
		group: 'general',
		get label() { return m.prompt_direct_access_omni_header(); },
		// The original listens for Ctrl+D and Cmd+D everywhere; Ctrl+D on a Mac deletes forward in a text field, so only Cmd is taken there.
		bindings: [[{ key: 'd', mod: 'primary' }]],
		action: { type: 'direct-access' }
	},
	{
		id: 'show-shortcuts',
		group: 'general',
		get label() { return m.nav_shortcuts_show(); },
		bindings: [[{ key: '?' }]],
		action: { type: 'show-shortcuts' }
	},
	{
		id: 'refresh-custom-css',
		group: 'general',
		get label() { return m.nav_shortcuts_refresh_custom_css(); },
		// By code: with Alt held a Mac types another character for the key.
		bindings: [[{ key: 'r', code: 'KeyR', alt: true, shift: true }]],
		action: { type: 'refresh-custom-css' }
	},
	// The pages, with the nav's own labels (nav-items.ts).
	page('goto-feed', 'f', '/feed', () => m.nav_tooltip_feed()),
	page('goto-friends-locations', 'l', '/friends-locations', () => m.nav_tooltip_friends_locations()),
	page('goto-game-log', 'g', '/game-log', () => m.nav_tooltip_game_log()),
	page('goto-player-list', 'p', '/player-list', () => m.nav_tooltip_player_list()),
	page('goto-search', '/', '/search', () => m.nav_tooltip_search()),
	page('goto-favorite-friends', 'v', '/favorite-friends', () => m.nav_tooltip_favorite_friends()),
	page('goto-favorite-worlds', 'w', '/favorite-worlds', () => m.nav_tooltip_favorite_worlds()),
	page('goto-favorite-avatars', 'a', '/favorite-avatars', () => m.nav_tooltip_favorite_avatars()),
	page('goto-friend-log', 'o', '/friend-log', () => m.nav_tooltip_friend_log()),
	page('goto-friend-list', 'i', '/friend-list', () => m.nav_tooltip_friend_list()),
	page('goto-moderation', 'm', '/moderation', () => m.nav_tooltip_moderation()),
	page('goto-notification', 'n', '/notification', () => m.side_panel_notifications()),
	page('goto-my-avatars', 'y', '/my-avatars', () => m.nav_tooltip_my_avatars()),
	page('goto-charts', 'c', '/charts-instance', () => m.nav_tooltip_charts()),
	page('goto-tools', 't', '/tools', () => m.nav_tooltip_tools()),
	page('goto-settings', 's', '/settings', () => m.nav_tooltip_settings())
];

/** The part of a `KeyboardEvent` the dispatcher reads. */
export type KeyPress = {
	key: string;
	code?: string;
	ctrlKey?: boolean;
	metaKey?: boolean;
	altKey?: boolean;
	shiftKey?: boolean;
	repeat?: boolean;
	isComposing?: boolean;
};

/** Where the focus is: on the page, in something that takes typed text, or inside a dialog or menu. */
export type FocusKind = 'page' | 'typing' | 'overlay';

/** The part of an element `focusKind` reads. */
export type FocusTarget = { tagName: string; type?: string; isContentEditable?: boolean; closest?: (selector: string) => unknown };

/** Input types that take no typed text, so a key pressed on them is not typing. */
const NOT_TEXT_INPUTS = new Set(['button', 'checkbox', 'color', 'file', 'image', 'radio', 'range', 'reset', 'submit']);

export function focusKind(target: FocusTarget | null | undefined): FocusKind {
	if (!target || typeof target.tagName !== 'string') return 'page';
	const tag = target.tagName.toLowerCase();
	if (tag === 'textarea' || tag === 'select' || target.isContentEditable) return 'typing';
	if (tag === 'input' && !NOT_TEXT_INPUTS.has((target.type ?? 'text').toLowerCase())) return 'typing';
	// The select and command components are not form elements; they take typed text by their role.
	if (target.closest?.('[role="textbox"], [role="searchbox"], [role="combobox"]')) return 'typing';
	// A key pressed in a dialog or a menu belongs to it, not to the page behind it.
	if (target.closest?.('[role="dialog"], [role="alertdialog"], [role="menu"], [role="listbox"]')) return 'overlay';
	return 'page';
}

const BROWSER_KEYS_WITH_MOD = new Set([
	// Tabs, windows, the address bar, find, print, save, open, history, downloads, source, quit.
	...'tnwrlfgpsohjuqi',
	// The clipboard and undo.
	...'acvxzy',
	// Tab by number, and zoom.
	...'0123456789+-=',
	'tab',
	'pageup',
	'pagedown'
]);

/**
 * Whether the browser does something with the combination that a page should leave alone: its
 * tab, window, address bar, find, clipboard and zoom keys with Ctrl or Cmd, and the function keys.
 * No shortcut may be bound to one of these, and the dispatcher never acts on one.
 */
export function browserOwns(press: KeyPress): boolean {
	const key = press.key.toLowerCase();
	if (/^f\d{1,2}$/.test(key)) return true;
	return (!!press.ctrlKey || !!press.metaKey) && BROWSER_KEYS_WITH_MOD.has(key);
}

const MODIFIER_KEYS = new Set(['shift', 'control', 'alt', 'altgraph', 'meta', 'capslock', 'os']);
const isLetter = (key: string) => /^[a-z]$/.test(key);
/** A binding that needs Ctrl or Cmd cannot be typed text, so it works with the focus anywhere, as the original's do. */
const worksAnywhere = (binding: ShortcutBinding) => !!binding[binding.length - 1].mod;

function keyMatches(key: ShortcutKey, press: KeyPress, mac: boolean): boolean {
	const ctrl = !!press.ctrlKey;
	const meta = !!press.metaKey;
	if (key.mod === 'primary' ? (mac ? !meta || ctrl : !ctrl || meta) : key.mod === 'either' ? !ctrl && !meta : ctrl || meta) return false;
	if (!!press.altKey !== !!key.alt) return false;
	const chord = !!key.mod || !!key.alt || !!key.shift;
	// A lone letter is the unshifted one; a lone symbol ("?", "/") needs Shift on some layouts and not on others.
	if ((chord || isLetter(key.key)) && !!press.shiftKey !== !!key.shift) return false;
	return key.code ? press.code === key.code : press.key.toLowerCase() === key.key;
}

/** The first key of a sequence that has been pressed, and when. */
export type PendingSequence = { first: string; at: number };

export type DispatchContext = {
	/** The setting: off means no shortcut does anything. */
	enabled: boolean;
	focus: FocusKind;
	mac: boolean;
	/** The time of the press, in milliseconds. */
	now: number;
	/** What the previous press left, if anything. */
	pending?: PendingSequence;
};

export type DispatchResult = {
	/** The shortcut the press completes. */
	shortcut?: Shortcut;
	/** A sequence the press has begun, or one still waiting; hand it to the next call. */
	pending?: PendingSequence;
};

/**
 * What a key press means: a shortcut to act on, the start of a sequence, or nothing. Pure, so the
 * caller keeps `pending` between presses and passes the time in.
 *
 * Nothing fires for a key the browser owns, a held key repeating, or text being composed. With
 * the focus where text is typed or inside a dialog or menu, only the bindings that need Ctrl or
 * Cmd fire. A sequence's second key must come within SEQUENCE_TIMEOUT_MS; a key that does not
 * complete the sequence is read as a first press again.
 */
export function dispatchShortcut(press: KeyPress, context: DispatchContext, shortcuts: readonly Shortcut[] = SHORTCUTS): DispatchResult {
	if (!context.enabled) return {};
	// Shift on the way to "?" is not the next key of a sequence.
	if (MODIFIER_KEYS.has(press.key.toLowerCase())) return { pending: context.pending };
	if (press.repeat || press.isComposing || browserOwns(press)) return {};

	const usable = (binding: ShortcutBinding) => context.focus === 'page' || worksAnywhere(binding);
	const pending = context.pending && context.now - context.pending.at <= SEQUENCE_TIMEOUT_MS ? context.pending : undefined;

	if (pending) {
		for (const shortcut of shortcuts) {
			for (const binding of shortcut.bindings) {
				if (binding.length === 2 && usable(binding) && binding[0].key === pending.first && keyMatches(binding[1], press, context.mac)) return { shortcut };
			}
		}
	}
	for (const shortcut of shortcuts) {
		for (const binding of shortcut.bindings) {
			if (binding.length === 1 && usable(binding) && keyMatches(binding[0], press, context.mac)) return { shortcut };
		}
	}
	for (const shortcut of shortcuts) {
		for (const binding of shortcut.bindings) {
			if (binding.length === 2 && usable(binding) && keyMatches(binding[0], press, context.mac)) return { pending: { first: binding[0].key, at: context.now } };
		}
	}
	return {};
}

/** The key caps a key is shown as: `['Ctrl', 'K']`, `['⌘', 'D']`, `['?']`. */
export function keyCaps(key: ShortcutKey, mac: boolean): string[] {
	const caps: string[] = [];
	if (key.mod) caps.push(mac ? '⌘' : 'Ctrl');
	if (key.alt) caps.push(mac ? '⌥' : 'Alt');
	if (key.shift) caps.push(mac ? '⇧' : 'Shift');
	caps.push(isLetter(key.key) ? key.key.toUpperCase() : key.key);
	return caps;
}

/** The key caps of a shortcut's first binding, for a hint beside the thing it opens. */
export function shortcutCaps(id: string, mac: boolean, shortcuts: readonly Shortcut[] = SHORTCUTS): string[] {
	const binding = shortcuts.find((shortcut) => shortcut.id === id)?.bindings[0] ?? [];
	return binding.flatMap((key) => keyCaps(key, mac));
}

/** The shortcuts of one group, in the table's order: what the dialog lists. */
export function shortcutsIn(group: ShortcutGroup, shortcuts: readonly Shortcut[] = SHORTCUTS): Shortcut[] {
	return shortcuts.filter((shortcut) => shortcut.group === group);
}
