import { describe, expect, test } from 'vitest';
import type { LiveControl, VoiceProfile } from '../avatars/voice-controls-api.js';
import {
	addAliases, aliasesOf, aliasProblem, changedKeys, editFor, expectedValues, flip, groupControls, isInverted,
	pickedKeys, presetProblem, presetsFor, settable, valueText, withEdit, withoutPreset, withPreset
} from '../avatars/voice-controls.js';

const control = (key: string, more: Partial<LiveControl> = {}): LiveControl => ({ key, label: key, menu: '', kind: 'bool', aliases: [], value: false, inverted: false, ...more });
const profile = (more: Partial<VoiceProfile> = {}): VoiceProfile => ({ revision: 3, avatars: {}, presets: {}, phrases: {}, preferences: {}, matches: [], controls: [], ...more });
const edit = (key: string, more = {}) => ({ avatarId: 'a', key, aliases: [] as string[], inverted: null, links: [] as string[], ...more });

describe('direction', () => {
	test("the account's choice goes before the agent's, and only a bool has one", () => {
		expect(isInverted(control('Hide', { inverted: true }))).toBe(true);
		expect(isInverted(control('Hide', { inverted: true }), edit('Hide', { inverted: false }))).toBe(false);
		expect(isInverted(control('Hide', { inverted: true }), edit('Hide'))).toBe(true);
		expect(isInverted(control('Glow', { kind: 'float', inverted: true }))).toBe(false);
	});

	test('flipping an inverted value twice gives it back', () => {
		for (const value of [true, false]) for (const inverted of [true, false]) expect(flip(flip(value, inverted), inverted)).toBe(value);
		expect(flip(false, true)).toBe(true);
	});

	test('a value in words is what the person sees', () => {
		expect(valueText(control('Hide'), false, true, 'On', 'Off')).toBe('On');
		expect(valueText(control('Glow', { kind: 'float' }), 0.254, false, 'On', 'Off')).toBe('25%');
		expect(valueText(control('Hair', { kind: 'int' }), 3, false, 'On', 'Off')).toBe('3');
	});
});

describe('links', () => {
	const controls = [control('Hat'), control('Hair'), control('Ears'), control('Glow', { kind: 'float', value: 0 })];

	test('the same parameter value is expected one step along, on the bools the avatar has', () => {
		const p = profile({ controls: [edit('Hat', { inverted: true, links: ['Hair', 'Gone', 'Glow'] }), edit('Hair', { links: ['Ears', 'Hat'] })] });
		expect(expectedValues(controls, p, 'a', 'Hat', true)).toEqual({ Hat: true, Hair: true });
		expect(expectedValues(controls, p, 'b', 'Hat', true)).toEqual({ Hat: true });
		expect(expectedValues(controls, null, 'a', 'Glow', 0.5)).toEqual({ Glow: 0.5 });
	});
});

describe('groups', () => {
	const controls = [
		control('x/Loose'),
		control('Shirt 10', { menu: 'Clothes' }),
		control('Shirt 2', { menu: 'Clothes' }),
		control('Glow', { menu: 'Body', kind: 'float', value: 0 })
	];

	test('by menu, names in number order, those in no menu last', () => {
		expect(groupControls(controls, null, 'a').map((g) => [g.menu, g.controls.map((c) => c.key)])).toEqual([
			['Body', ['Glow']],
			['Clothes', ['Shirt 2', 'Shirt 10']],
			['', ['x/Loose']]
		]);
	});

	test("a search finds the menu and the account's own names, every word of it", () => {
		const p = profile({ controls: [edit('Shirt 2', { aliases: ['Cozy top'] })] });
		const found = (search: string, kind?: 'float') => groupControls(controls, p, 'a', search, kind).flatMap((g) => g.controls.map((c) => c.key));
		expect(found('clothes cozy')).toEqual(['Shirt 2']);
		expect(found('clothes')).toEqual(['Shirt 2', 'Shirt 10']);
		expect(found('clothes', 'float')).toEqual([]);
		expect(found('', 'float')).toEqual(['Glow']);
	});
});

describe('picking', () => {
	test('what differs from the start, without the noise of a rounded float', () => {
		const start = new Map<string, boolean | number>([['Hat', false], ['Glow', 0.5], ['Hair', 1]]);
		const now = [control('Hat', { value: true }), control('Glow', { kind: 'float', value: 0.503 }), control('Hair', { kind: 'int', value: 2 }), control('New', { value: true })];
		expect(changedKeys(start, now)).toEqual(['Hat', 'Hair']);
	});

	test('the newest is first, and one that changed back stays', () => {
		expect(pickedKeys(['Hat'], ['Hair'])).toEqual(['Hair', 'Hat']);
		expect(pickedKeys(['Hair', 'Hat'], ['Hat'])).toEqual(['Hair', 'Hat']);
	});
});

describe('aliases', () => {
	test('typed names are split, trimmed and taken once whatever the case', () => {
		expect(addAliases(['Hat'], ' cap,  big   hat, HAT, ,cap')).toEqual(['Hat', 'cap', 'big hat']);
	});

	test('a name another control answers to is refused, one of another avatar is not', () => {
		const hat = control('Hat');
		const controls = [hat, control('Hair', { label: 'Long hair', aliases: ['mane'] }), control('Ears')];
		const p = profile({ controls: [edit('Ears', { aliases: ['Kitty'] }), { ...edit('Hair', { aliases: ['fluff'] }), avatarId: 'b' }] });
		const problem = (name: string) => aliasProblem(name, hat, controls, p, 'a');
		expect([problem('kitty'), problem('MANE'), problem('long hair')]).toEqual(['taken', 'taken', 'taken']);
		expect([problem('fluff'), problem('hat')]).toEqual([null, null]);
		expect([problem('x'.repeat(65)), problem('a\u0007b')]).toEqual(['invalid', 'invalid']);
	});

	test("the account's names stand before the agent's, each once", () => {
		expect(aliasesOf(profile({ controls: [edit('Hat', { aliases: ['Cap'] })] }), 'a', control('Hat', { aliases: ['cap', 'hat a'] }))).toEqual(['Cap', 'hat a']);
	});
});

describe('the profile', () => {
	const full = profile({
		avatars: { Red: 'a' },
		presets: { cozy: { avatarId: 'a', values: { Hat: true } }, party: { avatarId: 'b', values: { Hat: true } } },
		phrases: { 'bed time': 'load cozy', 'keep it': 'save as Cozy', 'dance time': 'load party' },
		preferences: { Sleep: { 'preset:cozy': 2, a: 1 } },
		matches: [{ phrase: 'red', avatarId: 'a', parameter: null, confirmations: 1 }],
		controls: [edit('Hat', { aliases: ['cap'] }), { ...edit('Hat'), avatarId: 'b', inverted: true }]
	});

	test('an edit replaces only its own control and keeps everything else', () => {
		const next = withEdit(full, edit('Hat', { links: ['Hair'] }));
		expect(next).toEqual({ ...full, controls: [full.controls![1], edit('Hat', { links: ['Hair'] })] });
		expect(editFor(next, 'b', 'Hat')?.inverted).toBe(true);
	});

	test('an edit that says nothing is not kept, and one that says not inverted is', () => {
		expect(withEdit(full, edit('Hat')).controls).toHaveLength(1);
		expect(withEdit(full, edit('Hat', { inverted: false })).controls).toHaveLength(2);
	});

	test('a deleted preset takes the phrases and preferences that name it along', () => {
		expect(withoutPreset(full, 'cozy')).toEqual({ ...full, presets: { party: full.presets.party }, phrases: { 'dance time': 'load party' }, preferences: { Sleep: { a: 1 } } });
	});

	test('a preset name is taken across avatars and cases, unless it is the one replaced', () => {
		expect(presetProblem('Party', 1, full)).toBe('taken');
		expect(presetProblem('cozy', 1, full, 'cozy')).toBeNull();
		expect(presetProblem('  ', 1, full)).toBe('invalid');
		expect(presetProblem('new', 0, full)).toBe('empty');
		expect(presetProblem('new', 65, full)).toBe('tooMany');
		expect(withPreset(full, 'new', { avatarId: 'a', values: { Hat: false } }).presets.new.values).toEqual({ Hat: false });
	});

	test("presets are this avatar's, with what is missing and whether it is worn", () => {
		const p = profile({ presets: { on: { avatarId: 'a', values: { Hat: true } }, old: { avatarId: 'a', values: { Hat: true, Gone: 1 } }, other: { avatarId: 'b', values: { Hat: true } } } });
		expect(presetsFor(p, 'a', [control('Hat', { value: true })]).map(({ name, missing, active }) => ({ name, missing, active }))).toEqual([
			{ name: 'old', missing: ['Gone'], active: false },
			{ name: 'on', missing: [], active: true }
		]);
	});
});

test('a value outside what a parameter can be set to cannot be saved', () => {
	expect(settable(control('Speed', { kind: 'float', value: 3.5 }))).toBe(false);
	expect(settable(control('Speed', { kind: 'float', value: -1 }))).toBe(true);
	expect(settable(control('Hair', { kind: 'int', value: 256 }))).toBe(false);
	expect(settable(control('Hat'))).toBe(true);
});
