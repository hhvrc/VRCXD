import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { beforeEach, describe, expect, test } from 'vitest';
import { render } from 'svelte/server';
import CustomLogs from '../components/settings/custom-logs.svelte';
import * as logs from '../settings/custom-logs.js';
import { CustomLogEditor, customLogEditor } from '../settings/custom-logs.svelte.js';

// The agent's `custom_logs.rs` decides about a rule and a line; the browser's copy of it has to say
// the same. The cases are those of the agent's own tests.
const { MAX_DELAY_SECONDS, MAX_PATTERN_CHARS, MAX_RULES, importCustomLogs, previewCustomLogs, ruleProblem } = logs;

const WORLD = 'wrld_00000000-0000-0000-0000-000000000001';
const DAMAGE = 'Player [#] Dealt (0,100) Damage to [#]';
const rule = (pattern: string, delaySeconds: number | null = 0, world = WORLD) => ({ world, pattern, delaySeconds });

const outcomes = (rules: logs.CustomLogRule[], sample: string) => previewCustomLogs(rules, WORLD, sample);
const matched = (pattern: string, message: string) => {
	const [line] = outcomes([rule(pattern)], message);
	return line?.kind === 'event' ? line.text : null;
};
const timed = (second: number, message: string) => `2026.01.02 10:00:${String(second).padStart(2, '0')} Log        -  ${message}`;

describe('upstream #1974 the browser reads rules as the agent does', () => {
	const source = readFileSync(fileURLToPath(new URL('../../../../agent/src/custom_logs.rs', import.meta.url)), 'utf8');

	test('its limits are the agent\'s', () => {
		for (const name of ['MAX_RULES', 'MAX_PATTERN_CHARS', 'MAX_ANY_WORDS', 'MIN_LITERAL', 'MAX_DELAY_SECONDS', 'MAX_BOUND', 'MAX_MESSAGE_BYTES', 'MAX_OUTPUT_CHARS', 'MAX_PER_SECOND'] as const) {
			const written = new RegExp(`const ${name}: \\w+ = ([^;]+);`).exec(source)?.[1] ?? '';
			expect(written.split('*').reduce((product, part) => product * Number(part), 1), name).toBe(logs[name]);
		}
	});

	test('its lists of VRChat\'s lines and private text are the agent\'s', () => {
		for (const name of ['VRCHAT_TAGS', 'VRCHAT_STARTS', 'PRIVATE'] as const) {
			const written = new RegExp(`const ${name}: &\\[&str\\] = &\\[([\\s\\S]*?)\\n\\];`).exec(source)?.[1] ?? '';
			expect([...written.matchAll(/"((?:[^"\\]|\\.)*)"/g)].map((match) => JSON.parse(match[0])), name).toEqual(logs[name]);
		}
	});

	test('the rules it cannot use, and why', () => {
		for (const [pattern, problem] of [
			['', 'literal'],
			['[#] [#]', 'literal'],
			['(0,100) hp', 'literal'],
			['Boss[#]', 'literal'],
			['Took (9,1) damage', 'range'],
			['Took (0,1000000000000001) damage', 'range'],
			['Took (0, 9) damage', 'range_space'],
			['Health (0,9)/(0,9)', 'two_slots'],
			['Health [#][#]', 'two_slots'],
			['Say [#] [#] [#] [#] [#]', 'any_words'],
			['a'.repeat(MAX_PATTERN_CHARS + 1), 'long'],
			['Round \ud83d', 'characters'],
			['\u{1f3a3}'.repeat(MAX_PATTERN_CHARS - 4) + ' abc', null],
			['Round (over)', null],
			['Round (a,b)', null],
			['Score x(-5,10)!', null]
		] as const) {
			expect(ruleProblem(rule(pattern)), pattern).toBe(problem);
		}
		for (const world of ['', '*', 'wrld_', ` ${WORLD}`, `${WORLD}:123`, `${WORLD}\n`]) expect(ruleProblem(rule('Round over', 0, world)), world).toBe('world');
		for (const delay of [-1, 1.5, NaN, MAX_DELAY_SECONDS + 1]) expect(ruleProblem(rule('Round over', delay)), String(delay)).toBe('delay');
		for (const delay of [null, 0, MAX_DELAY_SECONDS]) expect(ruleProblem(rule('Round over', delay))).toBeNull();
	});

	test('the request\'s own example', () => {
		const hit = 'Custom: Player Ann Dealt 50 Damage to Bob';
		expect(matched(DAMAGE, 'Player Ann Dealt 50 Damage to Bob')).toBe(hit);
		expect(matched(DAMAGE, '[FISH] Player Ann Dealt 50 Damage to Bob the quick brown fox')).toBe(hit);
		expect(matched(DAMAGE, 'Player <color=#ff0000>Ann</color> Dealt <color=red>50</color> Damage to Bob')).toBe(hit);
		for (const other of ['Player Ann Dealt 101 Damage to Bob', 'Player Ann Dealt -1 Damage to Bob', 'Player Ann dealt 50 damage to Bob', 'Player Ann Dealt 50 Damage to', 'Player Ann Smith Dealt 50 Damage to Bob']) {
			expect(matched(DAMAGE, other), other).toBeNull();
		}
	});

	test('a range takes both its ends and plain numbers only', () => {
		for (const value of ['-5', '10', '9.99', '007']) expect(matched('Score x(-5,10)!', `Score x${value}!`), value).not.toBeNull();
		for (const value of ['-5.1', '10.01', '+1', '1e0', 'NaN', 'inf', '1.', '1.2.3', '']) expect(matched('Score x(-5,10)!', `Score x${value}!`), value).toBeNull();
	});

	test('a placeholder beside other text in its word', () => {
		expect(matched('Caught <[#]>!', 'Caught <Tuna>! wow')).toBe('Custom: Caught <Tuna>!');
		expect(matched('Caught <[#]>!', 'Caught <>!')).toBeNull();
		expect(matched('Caught a[#]a', 'Caught a')).toBeNull();
	});

	test('VRChat\'s own lines, private text and long messages', () => {
		for (const start of ['[Behaviour] ', '[Authentication - x] ', '[API] ', 'Received Notification: ', '<color=red>[API] ']) {
			expect(outcomes([rule('Name [#]')], `${start}Name Ann`)[0].kind, start).toBe('vrchat');
		}
		expect(matched('Name [#]', '[Boss Fight] Name Ann')).not.toBeNull();
		for (const value of ['https://example.com/x', 'C:\\Users\\ann', '/home/ann', 'wrld_x:1', 'authcookie_x', 'Token=x', 'eyJhbGciOi', `${'a'.repeat(400)}token=x`]) {
			expect(outcomes([rule('Loaded [#]')], `Loaded ${value}`)[0].kind, value).toBe('private');
		}
		expect(matched('Loaded [#]', 'Loaded Heyjude')).not.toBeNull();
		const long = matched('Loaded [#]', `Loaded \u001b${'\u3042'.repeat(1000)}`) ?? '';
		expect([...long]).toHaveLength('Custom: '.length + logs.MAX_OUTPUT_CHARS + 1);
		expect(long).not.toContain('\u001b');
		expect(outcomes([rule('Loaded [#]')], `Loaded ${'a'.repeat(4096)}`)[0].kind).toBe('long');
	});

	test('timed lines count the delay of each rule, and bare messages do not', () => {
		const rules = [rule('Hit [#]', 10), rule('Miss [#]', null)];
		const sample = [timed(0, 'Hit a'), timed(9, 'Hit b'), timed(9, 'Miss a'), timed(9, 'Miss b'), timed(10, 'Miss c'), timed(10, 'Hit c'), 'Hit d'].join('\r\n');
		expect(outcomes(rules, sample).map(({ kind }) => kind)).toEqual(['event', 'delayed', 'event', 'delayed', 'event', 'event', 'continuation']);
		expect(outcomes(rules, 'Hit a\n\nHit b').map(({ kind }) => kind)).toEqual(['event', 'event']);
	});

	test('a flood is cut off within its second', () => {
		const sample = [...Array.from({ length: 25 }, (_, i) => timed(0, `Hit ${i}`)), timed(1, 'Hit again')].join('\n');
		const kinds = outcomes([rule('Hit [#]')], sample).map(({ kind }) => kind);
		expect(kinds.filter((kind) => kind === 'event')).toHaveLength(21);
		expect(kinds.slice(20, 25)).toEqual(Array(5).fill('flood'));
		expect(kinds[25]).toBe('event');
	});

	test('a sample is followed from world to world', () => {
		const sample = ['Round over', '[Behaviour] OnLeftRoom', 'Round over', '[Behaviour] Joining wrld_other:1', 'Round over', `[Behaviour] Joining ${WORLD}:1~region(eu)`, 'Round over'].join('\n');
		expect(outcomes([rule('Round over')], sample).map(({ kind }) => kind)).toEqual(['event', 'vrchat', 'other_world', 'vrchat', 'other_world', 'vrchat', 'event']);
	});

	test('the first rule that matches decides, and an unusable one is passed over', () => {
		expect(outcomes([rule('[#]'), rule('Round [#]'), rule('Round over')], 'Round over')).toEqual([{ line: 'Round over', kind: 'event', rule: 1, text: 'Custom: Round over' }]);
	});
});

describe('upstream #1974 importing and exporting only customLogs', () => {
	const written = { world: WORLD, pattern: DAMAGE, delaySeconds: 5 };

	test('a list, an object, a whole settings file and the bare line', () => {
		const file = { serverAddress: 'http://server:5280', token: 'made-up-secret', customLogs: [written] };
		for (const text of [JSON.stringify([written]), JSON.stringify({ customLogs: [written] }), JSON.stringify(file), `"customLogs": ${JSON.stringify([written])},`]) {
			const result = importCustomLogs(text);
			expect(result).toEqual({ rules: [written] });
			expect(JSON.stringify(result)).not.toContain('made-up-secret');
		}
	});

	test('errors never quote the text', () => {
		for (const text of ['{"token":"made-up-secret",', '{"token":"made-up-secret"}', '[{"world":"made-up-secret"}]']) {
			const result = importCustomLogs(text);
			expect('error' in result && result.error).toBeTruthy();
			expect(JSON.stringify(result)).not.toContain('made-up-secret');
		}
	});

	test('fields the agent could not read stop it, a wrong pattern does not', () => {
		for (const bad of [{ pattern: 'Round over' }, { ...written, delay: 5 }, { ...written, delaySeconds: '5' }, { ...written, delaySeconds: null }, 'Round over', null]) {
			expect(importCustomLogs(JSON.stringify([written, bad]))).toEqual({ error: expect.stringContaining('Rule 2') });
		}
		expect(importCustomLogs(JSON.stringify([{ world: 'x', pattern: '' }]))).toEqual({ rules: [{ world: 'x', pattern: '', delaySeconds: null }] });
		expect(importCustomLogs(JSON.stringify(Array(MAX_RULES + 1).fill(written)))).toEqual({ error: expect.stringContaining(String(MAX_RULES)) });
	});

	test('what is exported reads back the same, and an unset delay stays unset', () => {
		const rules = [rule(DAMAGE, 5), rule('Say "hi" \\ [#]', null)];
		expect(logs.exportCustomLogs(rules)).toEqual({ customLogs: [written, { world: WORLD, pattern: 'Say "hi" \\ [#]' }] });
		expect(importCustomLogs(JSON.stringify(logs.exportCustomLogs(rules)))).toEqual({ rules });
		expect(importCustomLogs(logs.customLogsMember(rules))).toEqual({ rules });
		expect(JSON.parse(`{"serverAddress":"x",${logs.customLogsMember(rules)}}`)).toMatchObject({ serverAddress: 'x', customLogs: [written, {}] });
	});
});

describe('the custom log editor', () => {
	beforeEach(() => (customLogEditor.rules = []));

	test('exports only when every rule can be used', () => {
		const editor = new CustomLogEditor();
		expect(editor.canExport).toBe(false);
		editor.add();
		expect(editor.problems).toEqual(['world']);
		Object.assign(editor.rules[0], rule('Round over'));
		expect(editor.canExport).toBe(true);
		editor.add();
		expect(editor.rules[1].world).toBe(WORLD);
		expect(editor.canExport).toBe(false);
		editor.moveUp(1);
		expect(editor.rules.map((r) => r.pattern)).toEqual(['', 'Round over']);
		editor.remove(0);
		expect(editor.canExport).toBe(true);
	});

	test('an import that fails or does not fit leaves the rules as they were', () => {
		const editor = new CustomLogEditor();
		const one = JSON.stringify([rule('Round over')]);
		expect(editor.import(one, false)).toBeNull();
		expect(editor.import(one, true)).toBeNull();
		expect(editor.rules).toHaveLength(2);
		expect(editor.import('nonsense', false)).toBeTruthy();
		expect(editor.import(JSON.stringify(Array(MAX_RULES - 1).fill(rule('Round over'))), true)).toContain(String(MAX_RULES));
		expect(editor.rules).toHaveLength(2);
		expect(editor.import(one, false)).toBeNull();
		expect(editor.rules).toHaveLength(1);
		while (!editor.full) editor.add();
		editor.add();
		expect(editor.rules).toHaveLength(MAX_RULES);
	});

	test('is drawn with each rule\'s fields and what is wrong with it', () => {
		customLogEditor.rules = [rule(DAMAGE, 5), rule('[#]')];
		const { body } = render(CustomLogs);
		expect(body).toContain(`value="${WORLD}"`);
		expect(body).toContain(`value="${DAMAGE}"`);
		expect(body.match(/role="alert"/g)).toHaveLength(1);
		expect(body).toContain(logs.ruleProblemText('literal'));
	});
});
