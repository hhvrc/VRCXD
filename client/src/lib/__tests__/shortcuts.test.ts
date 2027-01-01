import { describe, expect, test } from 'vitest';
import {
	SEQUENCE_TIMEOUT_MS,
	SHORTCUTS,
	browserOwns,
	dispatchShortcut,
	focusKind,
	keyCaps,
	shortcutCaps,
	shortcutsIn,
	type DispatchContext,
	type KeyPress,
	type ShortcutKey
} from '../nav/shortcuts.js';

const onPage: DispatchContext = { enabled: true, focus: 'page', mac: false, now: 0 };
const key = (value: string, more: Partial<KeyPress> = {}): KeyPress => ({ key: value, ...more });
const ctrl = (value: string, more: Partial<KeyPress> = {}) => key(value, { ctrlKey: true, ...more });
const cmd = (value: string, more: Partial<KeyPress> = {}) => key(value, { metaKey: true, ...more });
const idOf = (press: KeyPress, context: Partial<DispatchContext> = {}) => dispatchShortcut(press, { ...onPage, ...context }).shortcut?.id;

/** Presses one key after another, `gap` milliseconds apart, and returns what the last one did. */
function sequence(presses: KeyPress[], gap = 100, context: Partial<DispatchContext> = {}) {
	let pending: DispatchContext['pending'];
	let result = dispatchShortcut(presses[0], { ...onPage, ...context, now: 0 });
	for (let i = 0; i < presses.length; i++) {
		result = dispatchShortcut(presses[i], { ...onPage, ...context, now: i * gap, pending });
		pending = result.pending;
	}
	return result;
}

/** The press that a table key describes, on a Mac or elsewhere. */
function pressOf(k: ShortcutKey, mac: boolean): KeyPress {
	return { key: k.key, code: k.code, ctrlKey: !!k.mod && !mac, metaKey: !!k.mod && mac, altKey: !!k.alt, shiftKey: !!k.shift };
}

describe('the shortcut table', () => {
	test('every shortcut has its own id, a label and at least one binding of one or two keys', () => {
		expect(new Set(SHORTCUTS.map((s) => s.id)).size).toBe(SHORTCUTS.length);
		for (const shortcut of SHORTCUTS) {
			expect(shortcut.label, shortcut.id).not.toBe('');
			expect(shortcut.bindings.length, shortcut.id).toBeGreaterThan(0);
			for (const binding of shortcut.bindings) expect([1, 2], shortcut.id).toContain(binding.length);
		}
	});

	test('no two shortcuts share a binding, and no single key is also the start of a sequence', () => {
		const text = (binding: ShortcutKey[]) => binding.map((k) => JSON.stringify([k.key, k.mod ?? '', !!k.alt, !!k.shift])).join(' ');
		const all = SHORTCUTS.flatMap((s) => s.bindings.map(text));
		expect(new Set(all).size).toBe(all.length);
		const singles = SHORTCUTS.flatMap((s) => s.bindings.filter((b) => b.length === 1).map(text));
		const firsts = SHORTCUTS.flatMap((s) => s.bindings.filter((b) => b.length === 2).map((b) => text([b[0]])));
		expect(singles.filter((single) => firsts.includes(single))).toEqual([]);
	});

	test('no binding is a combination the browser owns', () => {
		for (const shortcut of SHORTCUTS) {
			for (const binding of shortcut.bindings) {
				for (const k of binding) for (const mac of [false, true]) expect(browserOwns(pressOf(k, mac)), shortcut.id).toBe(false);
			}
		}
	});

	test('every binding in the table reaches its own shortcut, on a Mac and elsewhere', () => {
		for (const mac of [false, true]) {
			for (const shortcut of SHORTCUTS) {
				for (const binding of shortcut.bindings) {
					const result = sequence(binding.map((k) => pressOf(k, mac)), 100, { mac });
					expect(result.shortcut?.id, `${shortcut.id} mac=${mac}`).toBe(shortcut.id);
				}
			}
		}
	});

	test('the pages go where the nav goes, each once', () => {
		const pages = shortcutsIn('navigation').map((s) => (s.action.type === 'goto' ? s.action.href : ''));
		expect(pages).toEqual(['/feed', '/friends-locations', '/game-log', '/player-list', '/search', '/favorite-friends', '/favorite-worlds', '/favorite-avatars', '/friend-log', '/friend-list', '/moderation', '/notification', '/my-avatars', '/charts-instance', '/tools', '/settings']);
		expect(shortcutsIn('general').map((s) => s.id)).toEqual(['quick-search', 'direct-access', 'show-shortcuts', 'refresh-custom-css']);
		expect(shortcutsIn('general').length + shortcutsIn('navigation').length).toBe(SHORTCUTS.length);
	});
});

describe('single keys and the original\'s combinations', () => {
	test('the original\'s Ctrl+K and Cmd+K open quick search on every platform, and "/" does too', () => {
		expect(idOf(ctrl('k'))).toBe('quick-search');
		expect(idOf(cmd('k'))).toBe('quick-search');
		expect(idOf(ctrl('k'), { mac: true })).toBe('quick-search');
		expect(idOf(ctrl('K'))).toBe('quick-search');
		expect(idOf(key('/'))).toBe('quick-search');
		expect(idOf(key('k'))).toBeUndefined();
	});

	test('upstream #1479 the original\'s Direct Access key is Ctrl+D, and Cmd+D alone on a Mac', () => {
		expect(idOf(ctrl('d'))).toBe('direct-access');
		expect(idOf(cmd('d'), { mac: true })).toBe('direct-access');
		expect(idOf(ctrl('d'), { mac: true })).toBeUndefined();
		expect(idOf(cmd('d'))).toBeUndefined();
		expect(idOf(ctrl('d', { shiftKey: true }))).toBeUndefined();
		expect(idOf(ctrl('d', { altKey: true }))).toBeUndefined();
		expect(idOf(key('d'))).toBeUndefined();
	});

	test('"?" opens the list with or without Shift, as layouts differ', () => {
		expect(idOf(key('?', { shiftKey: true }))).toBe('show-shortcuts');
		expect(idOf(key('?'))).toBe('show-shortcuts');
		expect(idOf(ctrl('?', { shiftKey: true }))).toBeUndefined();
	});

	test('the original\'s Alt+Shift+R goes by the key\'s position, whatever Alt makes it type', () => {
		expect(idOf(key('R', { code: 'KeyR', altKey: true, shiftKey: true }))).toBe('refresh-custom-css');
		expect(idOf(key('‰', { code: 'KeyR', altKey: true, shiftKey: true }), { mac: true })).toBe('refresh-custom-css');
		expect(idOf(key('r', { code: 'KeyR', altKey: true }))).toBeUndefined();
		expect(idOf(ctrl('r', { code: 'KeyR', altKey: true, shiftKey: true }))).toBeUndefined();
	});

	test('a held key repeating and text being composed do nothing', () => {
		expect(idOf(key('/', { repeat: true }))).toBeUndefined();
		expect(idOf(key('/', { isComposing: true }))).toBeUndefined();
		expect(idOf(ctrl('k', { repeat: true }))).toBeUndefined();
	});
});

describe('the typing guard', () => {
	test('where the focus is', () => {
		const inside = (selector: string) => ({ tagName: 'DIV', closest: (asked: string) => (asked.includes(selector) ? {} : null) });
		expect(focusKind(null)).toBe('page');
		expect(focusKind({ tagName: 'BODY' })).toBe('page');
		expect(focusKind({ tagName: 'BUTTON' })).toBe('page');
		expect(focusKind({ tagName: 'A', closest: () => null })).toBe('page');
		expect(focusKind({ tagName: 'INPUT' })).toBe('typing');
		expect(focusKind({ tagName: 'INPUT', type: 'text' })).toBe('typing');
		expect(focusKind({ tagName: 'INPUT', type: 'search' })).toBe('typing');
		expect(focusKind({ tagName: 'INPUT', type: 'password' })).toBe('typing');
		expect(focusKind({ tagName: 'INPUT', type: 'number' })).toBe('typing');
		expect(focusKind({ tagName: 'input', type: 'checkbox' })).toBe('page');
		expect(focusKind({ tagName: 'INPUT', type: 'range' })).toBe('page');
		expect(focusKind({ tagName: 'TEXTAREA' })).toBe('typing');
		expect(focusKind({ tagName: 'SELECT' })).toBe('typing');
		expect(focusKind({ tagName: 'DIV', isContentEditable: true })).toBe('typing');
		expect(focusKind({ tagName: 'SPAN', isContentEditable: true, closest: () => ({}) })).toBe('typing');
		expect(focusKind(inside('[role="combobox"]'))).toBe('typing');
		expect(focusKind(inside('[role="textbox"]'))).toBe('typing');
		expect(focusKind(inside('[role="dialog"]'))).toBe('overlay');
		expect(focusKind(inside('[role="menu"]'))).toBe('overlay');
		expect(focusKind({ tagName: 'INPUT', type: 'checkbox', closest: (asked: string) => (asked.includes('[role="dialog"]') ? {} : null) })).toBe('overlay');
	});

	test('single keys and sequences do not fire while typing or in a dialog', () => {
		for (const focus of ['typing', 'overlay'] as const) {
			expect(idOf(key('/'), { focus })).toBeUndefined();
			expect(idOf(key('?', { shiftKey: true }), { focus })).toBeUndefined();
			expect(idOf(key('R', { code: 'KeyR', altKey: true, shiftKey: true }), { focus })).toBeUndefined();
			expect(dispatchShortcut(key('g'), { ...onPage, focus })).toEqual({});
			expect(sequence([key('g'), key('f')], 100, { focus })).toEqual({});
		}
	});

	test('a sequence begun on the page does not finish in a field', () => {
		const begun = dispatchShortcut(key('g'), onPage);
		expect(begun.pending).toEqual({ first: 'g', at: 0 });
		expect(dispatchShortcut(key('f'), { ...onPage, focus: 'typing', now: 200, pending: begun.pending })).toEqual({});
	});

	test('the Ctrl and Cmd combinations fire anywhere, as the original\'s do', () => {
		for (const focus of ['typing', 'overlay'] as const) {
			expect(idOf(ctrl('k'), { focus })).toBe('quick-search');
			expect(idOf(ctrl('d'), { focus })).toBe('direct-access');
		}
	});
});

describe('sequences', () => {
	test('g, then a key, goes to the page', () => {
		const first = dispatchShortcut(key('g'), onPage);
		expect(first).toEqual({ pending: { first: 'g', at: 0 } });
		const second = dispatchShortcut(key('f'), { ...onPage, now: 300, pending: first.pending });
		expect(second.shortcut?.action).toEqual({ type: 'goto', href: '/feed' });
		expect(second.pending).toBeUndefined();
		expect(sequence([key('g'), key('g')]).shortcut?.id).toBe('goto-game-log');
		expect(sequence([key('g'), key('s')]).shortcut?.id).toBe('goto-settings');
		expect(sequence([key('g'), key('/')]).shortcut?.id).toBe('goto-search');
	});

	test('the second key alone does nothing', () => {
		expect(dispatchShortcut(key('f'), onPage)).toEqual({});
		expect(dispatchShortcut(key('s'), onPage)).toEqual({});
	});

	test('the second key counts up to the timeout and not after it', () => {
		expect(sequence([key('g'), key('f')], SEQUENCE_TIMEOUT_MS).shortcut?.id).toBe('goto-feed');
		expect(sequence([key('g'), key('f')], SEQUENCE_TIMEOUT_MS + 1)).toEqual({});
		expect(SEQUENCE_TIMEOUT_MS).toBe(1000);
	});

	test('after the timeout the key is a first press again', () => {
		expect(sequence([key('g'), key('g')], SEQUENCE_TIMEOUT_MS + 1)).toEqual({ pending: { first: 'g', at: SEQUENCE_TIMEOUT_MS + 1 } });
		expect(sequence([key('g'), key('/')], SEQUENCE_TIMEOUT_MS + 1).shortcut?.id).toBe('quick-search');
	});

	test('a sequence is used up by the page it goes to, and by a key that does not finish it', () => {
		expect(sequence([key('g'), key('f'), key('f')])).toEqual({});
		expect(sequence([key('g'), key('x'), key('f')])).toEqual({});
		expect(sequence([key('g'), key('?', { shiftKey: true })]).shortcut?.id).toBe('show-shortcuts');
	});

	test('a modifier pressed on the way to the second key keeps the sequence', () => {
		expect(sequence([key('g'), key('Shift', { shiftKey: true }), key('/', { shiftKey: true })]).shortcut?.id).toBe('goto-search');
	});

	test('letters with Shift, Ctrl, Cmd or Alt are not the sequence\'s keys', () => {
		expect(dispatchShortcut(key('G', { shiftKey: true }), onPage)).toEqual({});
		expect(dispatchShortcut(ctrl('g'), onPage)).toEqual({});
		expect(dispatchShortcut(key('g', { altKey: true }), onPage)).toEqual({});
		expect(sequence([key('g'), key('F', { shiftKey: true })])).toEqual({});
		expect(sequence([key('g'), cmd('f')], 100, { mac: true })).toEqual({});
		expect(sequence([key('g'), key('f', { altKey: true })])).toEqual({});
	});
});

describe('combinations the browser owns', () => {
	test('the tab, window, address bar, find, reload, clipboard, zoom and function keys are the browser\'s', () => {
		for (const letter of ['t', 'T', 'n', 'w', 'r', 'l', 'f', 'p', 's', 'c', 'v', 'x', 'z', '1', '9', '0', '+', '-', 'Tab']) {
			expect(browserOwns(ctrl(letter)), letter).toBe(true);
			expect(browserOwns(cmd(letter)), letter).toBe(true);
			expect(browserOwns(ctrl(letter, { shiftKey: true })), letter).toBe(true);
		}
		for (const fn of ['F1', 'F5', 'F11', 'F12']) expect(browserOwns(key(fn)), fn).toBe(true);
		expect(browserOwns(key('t'))).toBe(false);
		expect(browserOwns(key('f'))).toBe(false);
		expect(browserOwns(ctrl('k'))).toBe(false);
		expect(browserOwns(ctrl('d'))).toBe(false);
	});

	test('none of them does anything, alone or as the second key of a sequence', () => {
		const owned = [ctrl('t'), ctrl('w'), ctrl('r'), ctrl('l'), ctrl('f'), ctrl('1'), ctrl('5'), cmd('t'), cmd('w'), cmd('r'), cmd('l'), cmd('f'), cmd('3'), ctrl('T', { shiftKey: true }), ctrl('i', { shiftKey: true }), key('F5')];
		for (const press of owned) {
			for (const mac of [false, true]) {
				expect(dispatchShortcut(press, { ...onPage, mac }), press.key).toEqual({});
				expect(dispatchShortcut(press, { ...onPage, mac, now: 100, pending: { first: 'g', at: 0 } }), press.key).toEqual({});
			}
		}
	});

	test('a table that bound one would still not fire it', () => {
		const rogue = [{ id: 'rogue', group: 'general' as const, label: 'Rogue', bindings: [[{ key: 't', mod: 'primary' as const }], [{ key: 'f5' }]], action: { type: 'show-shortcuts' as const } }];
		expect(dispatchShortcut(ctrl('t'), onPage, rogue)).toEqual({});
		expect(dispatchShortcut(key('F5'), onPage, rogue)).toEqual({});
	});
});

describe('the setting', () => {
	test('turned off, nothing fires and no sequence begins or finishes', () => {
		const off = { enabled: false };
		expect(idOf(key('/'), off)).toBeUndefined();
		expect(idOf(key('?', { shiftKey: true }), off)).toBeUndefined();
		expect(idOf(ctrl('k'), off)).toBeUndefined();
		expect(idOf(ctrl('d'), off)).toBeUndefined();
		expect(idOf(key('R', { code: 'KeyR', altKey: true, shiftKey: true }), off)).toBeUndefined();
		expect(dispatchShortcut(key('g'), { ...onPage, ...off })).toEqual({});
		expect(dispatchShortcut(key('f'), { ...onPage, ...off, now: 100, pending: { first: 'g', at: 0 } })).toEqual({});
		expect(sequence([key('g'), key('f')], 100, off)).toEqual({});
	});
});

describe('what the dialog shows', () => {
	test('key caps follow the platform', () => {
		expect(keyCaps({ key: 'k', mod: 'either' }, false)).toEqual(['Ctrl', 'K']);
		expect(keyCaps({ key: 'k', mod: 'either' }, true)).toEqual(['⌘', 'K']);
		expect(keyCaps({ key: 'r', code: 'KeyR', alt: true, shift: true }, false)).toEqual(['Alt', 'Shift', 'R']);
		expect(keyCaps({ key: 'r', code: 'KeyR', alt: true, shift: true }, true)).toEqual(['⌥', '⇧', 'R']);
		expect(keyCaps({ key: '?' }, false)).toEqual(['?']);
		expect(keyCaps({ key: 'g' }, false)).toEqual(['G']);
	});

	test('the hints beside Quick Search and Direct Access are the table\'s first binding', () => {
		expect(shortcutCaps('quick-search', false)).toEqual(['Ctrl', 'K']);
		expect(shortcutCaps('direct-access', true)).toEqual(['⌘', 'D']);
		expect(shortcutCaps('show-shortcuts', false)).toEqual(['?']);
		expect(shortcutCaps('no-such-shortcut', false)).toEqual([]);
	});
});
