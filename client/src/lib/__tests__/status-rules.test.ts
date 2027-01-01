import { describe, expect, test } from 'vitest';
import {
	emptyConditions,
	emptySettings,
	isDirty,
	listsInOrder,
	moveRule,
	newRule,
	normalizeSettings,
	ordered,
	parseCount,
	removeRule,
	renumber,
	replaceRule,
	ruleProblem,
	saveBody,
	settingsProblem,
	timeZoneOptions,
	toggleWeekday,
	traceOf,
	withTimeZone,
	type StatusAutomationPreview,
	type StatusAutomationSettings,
	type StatusRule
} from '../settings/status-rules.js';

const rule = (id: string, changes: Partial<StatusRule> = {}): StatusRule => ({
	id,
	name: id,
	enabled: true,
	priority: 0,
	stopProcessing: false,
	conditions: emptyConditions(),
	status: 'busy',
	statusDescription: null,
	inviteAutoReply: null,
	...changes
});
const ids = (rules: StatusRule[]) => ordered(rules).map((r) => r.id);

describe('the order of the rules', () => {
	test('rules run by priority, and equal priorities in list order', () => {
		expect(ids([rule('late', { priority: 5 }), rule('early', { priority: 1 }), rule('also early', { priority: 1 })])).toEqual(['early', 'also early', 'late']);
	});

	test('renumbering makes the priorities the positions the user sees', () => {
		const rules = renumber([rule('c', { priority: 9 }), rule('a', { priority: -3 }), rule('b', { priority: 4 })]);
		expect(rules.map((r) => [r.id, r.priority])).toEqual([['a', 0], ['b', 1], ['c', 2]]);
	});

	test('a rule moves one place up or down and the ends stay', () => {
		const rules = [rule('a', { priority: 0 }), rule('b', { priority: 1 }), rule('c', { priority: 2 })];
		expect(ids(moveRule(rules, 'c', -1))).toEqual(['a', 'c', 'b']);
		expect(ids(moveRule(rules, 'a', 1))).toEqual(['b', 'a', 'c']);
		expect(ids(moveRule(rules, 'a', -1))).toEqual(['a', 'b', 'c']);
		expect(ids(moveRule(rules, 'c', 1))).toEqual(['a', 'b', 'c']);
		expect(ids(moveRule(rules, 'nobody', 1))).toEqual(['a', 'b', 'c']);
		expect(moveRule(rules, 'c', -1).map((r) => r.priority)).toEqual([0, 1, 2]);
	});

	test('removing a rule closes the gap, and replacing one keeps its place', () => {
		const rules = [rule('a', { priority: 0 }), rule('b', { priority: 1 }), rule('c', { priority: 2 })];
		expect(removeRule(rules, 'b').map((r) => [r.id, r.priority])).toEqual([['a', 0], ['c', 1]]);
		expect(replaceRule(rules, rule('b', { priority: 1, name: 'renamed' })).map((r) => r.name)).toEqual(['a', 'renamed', 'c']);
	});

	test('the lists are shown in the order they are asked', () => {
		expect(listsInOrder('contextFirst')).toEqual(['context', 'time']);
		expect(listsInOrder('timeFirst')).toEqual(['time', 'context']);
	});
});

describe('a new rule', () => {
	test('goes last in its list and is one the server takes', () => {
		const existing = [rule('a', { priority: 0 }), rule('b', { priority: 1 })];
		const time = newRule('time', existing, 'new', 'Evenings');
		expect(time.priority).toBe(2);
		expect(time.conditions.timeStart).toBe('18:00');
		expect(time.conditions.timeEnd).toBe('23:00');
		expect(ruleProblem(time, 'time')).toBeNull();

		const context = newRule('context', [], 'ctx', 'In an instance');
		expect(context.priority).toBe(0);
		expect(context.conditions.inInstance).toBe(true);
		expect(context.conditions.timeStart).toBeUndefined();
		expect(ruleProblem(context, 'context')).toBeNull();
	});
});

describe('what the server would refuse', () => {
	const when = (conditions: Partial<StatusRule['conditions']>, changes: Partial<StatusRule> = {}) => rule('r', { ...changes, conditions: { ...emptyConditions(), ...conditions } });

	test('a rule has to set something', () => {
		expect(ruleProblem(rule('r', { status: null }), 'context')).toBe('nothingSet');
		expect(ruleProblem(rule('r', { status: null, statusDescription: '' }), 'context')).toBeNull();
		expect(ruleProblem(rule('r', { status: null, inviteAutoReply: false }), 'context')).toBeNull();
	});

	test('the description is within VRChat\'s 32 characters and the name within 64', () => {
		expect(ruleProblem(rule('r', { statusDescription: 'x'.repeat(32) }), 'context')).toBeNull();
		expect(ruleProblem(rule('r', { statusDescription: 'x'.repeat(33) }), 'context')).toBe('descriptionTooLong');
		expect(ruleProblem(rule('r', { name: 'x'.repeat(65) }), 'context')).toBe('nameTooLong');
	});

	test('a time window has both ends, and a time rule has a window or days', () => {
		expect(ruleProblem(when({ timeStart: '22:00' }), 'context')).toBe('timeIncomplete');
		expect(ruleProblem(when({ timeStart: '22:00', timeEnd: '06:00' }), 'time')).toBeNull();
		expect(ruleProblem(when({}), 'time')).toBe('timeNeeded');
		expect(ruleProblem(when({ weekdays: [6] }), 'time')).toBeNull();
		// A context rule may ask nothing: it is the fallback.
		expect(ruleProblem(when({}), 'context')).toBeNull();
	});

	test('counts are whole, within the limits, and at least is not more than at most', () => {
		expect(ruleProblem(when({ minPlayers: 2, maxPlayers: 5 }), 'context')).toBeNull();
		expect(ruleProblem(when({ minPlayers: 5, maxPlayers: 2 }), 'context')).toBe('playersRange');
		expect(ruleProblem(when({ minFriends: 3, maxFriends: 1 }), 'context')).toBe('friendsRange');
		expect(ruleProblem(when({ maxFriends: -1 }), 'context')).toBe('countRange');
		expect(ruleProblem(when({ minPlayers: 1.5 }), 'context')).toBe('countRange');
		expect(ruleProblem(when({ minPlayers: 1001 }), 'context')).toBe('countRange');
	});

	test('the first rule in the wrong is named, and a list holds 32', () => {
		const settings: StatusAutomationSettings = { ...emptySettings(), timeRules: [rule('t', { conditions: { ...emptyConditions(), weekdays: [1] } })], contextRules: [rule('ok'), rule('bad', { status: null, priority: 1 })] };
		expect(settingsProblem(settings)).toEqual({ ruleId: 'bad', problem: 'nothingSet' });
		expect(settingsProblem({ ...settings, contextRules: [rule('ok')] })).toBeNull();
		const many = Array.from({ length: 33 }, (_, i) => rule(`r${i}`, { priority: i }));
		expect(settingsProblem({ ...emptySettings(), contextRules: many })).toBe('tooManyRules');
	});
});

describe('what is loaded and what is sent', () => {
	test('what the server leaves out as null is filled in', () => {
		const loaded = normalizeSettings({ enabled: true, timeZone: 'Europe/Oslo', order: 'timeFirst', timeRules: [], contextRules: [{ id: 'a', name: 'A', enabled: true, priority: 3, stopProcessing: false, conditions: { minFriends: 1 } } as unknown as StatusRule] });
		expect(loaded.order).toBe('timeFirst');
		expect(loaded.contextRules[0]).toEqual({ id: 'a', name: 'A', enabled: true, priority: 0, stopProcessing: false, conditions: { ...emptyConditions(), minFriends: 1 }, status: null, statusDescription: null, inviteAutoReply: null });
		expect(normalizeSettings(null)).toEqual(emptySettings());
		expect(normalizeSettings({ order: 'sideways' as never }).order).toBe('contextFirst');
	});

	test('the time zone defaults from the browser until the account has one', () => {
		expect(withTimeZone(emptySettings(), 'Europe/Oslo').timeZone).toBe('Europe/Oslo');
		expect(withTimeZone({ ...emptySettings(), timeZone: 'Asia/Tokyo' }, 'Europe/Oslo').timeZone).toBe('Asia/Tokyo');
		expect(withTimeZone(emptySettings(), '').timeZone).toBe('UTC');
	});

	test('the zone picker always offers UTC and the zone that is chosen', () => {
		expect(timeZoneOptions(['Europe/Oslo', 'Asia/Tokyo'], 'Etc/Unknown')).toEqual(['Asia/Tokyo', 'Etc/Unknown', 'Europe/Oslo', 'UTC']);
		expect(timeZoneOptions([], '')).toEqual(['UTC']);
	});

	test('a time rule is sent with only its time conditions, names trimmed and priorities in order', () => {
		const settings: StatusAutomationSettings = {
			...emptySettings(),
			timeRules: [rule('t', { name: ' Evenings ', priority: 7, conditions: { ...emptyConditions(), timeStart: '18:00', timeEnd: '23:00', weekdays: [6, 5], inInstance: true, friendIds: ['usr_a'] } })],
			contextRules: [rule('late', { priority: 4 }), rule('early', { priority: 2, conditions: { ...emptyConditions(), friendIds: ['usr_a'] } })]
		};
		const body = saveBody(settings);
		expect(body.timeRules[0].name).toBe('Evenings');
		expect(body.timeRules[0].priority).toBe(0);
		expect(body.timeRules[0].conditions).toEqual({ ...emptyConditions(), timeStart: '18:00', timeEnd: '23:00', weekdays: [5, 6] });
		expect(body.contextRules.map((r) => [r.id, r.priority])).toEqual([['early', 0], ['late', 1]]);
		expect(body.contextRules[0].conditions.friendIds).toEqual(['usr_a']);
	});

	test('the draft is unsaved only when what would be sent differs', () => {
		const stored: StatusAutomationSettings = { ...emptySettings(), contextRules: [rule('a')] };
		expect(isDirty(stored, stored)).toBe(false);
		expect(isDirty({ ...stored, contextRules: [rule('a', { name: 'a ' })] }, stored)).toBe(false);
		expect(isDirty({ ...stored, contextRules: [rule('a', { status: 'ask me' })] }, stored)).toBe(true);
		expect(isDirty({ ...stored, order: 'timeFirst' }, stored)).toBe(true);
	});
});

describe('the fields of the form', () => {
	test('a weekday toggles, kept in order', () => {
		expect(toggleWeekday([1, 5], 3)).toEqual([1, 3, 5]);
		expect(toggleWeekday([1, 3, 5], 3)).toEqual([1, 5]);
		expect(toggleWeekday([], 0)).toEqual([0]);
	});

	test('an empty count is not asked, and a typed one is a whole number within the limits', () => {
		expect(parseCount('')).toBeNull();
		expect(parseCount('  ')).toBeNull();
		expect(parseCount('3')).toBe(3);
		expect(parseCount('2.9')).toBe(2);
		expect(parseCount('-4')).toBe(0);
		expect(parseCount('5000')).toBe(1000);
		expect(parseCount('many')).toBeNull();
	});
});

describe('the preview', () => {
	const preview: StatusAutomationPreview = {
		evaluation: {
			status: { value: 'busy', ruleId: 'private', ruleName: 'Private' },
			rules: [
				{ id: 'private', list: 'context', outcome: 'matched', failed: [], claimed: ['status'] },
				{ id: 'evenings', list: 'time', outcome: 'failed', failed: ['time'], claimed: [] }
			],
			localTime: '2026-10-14T09:30',
			weekday: 3,
			timeZone: 'Europe/Oslo'
		},
		context: { gameRunning: true, location: 'wrld_x:1', instanceType: 'invite', players: 2, friends: 1 },
		currentStatus: 'active',
		currentStatusDescription: '',
		active: true,
		overridden: false
	};

	test('says what became of each rule, and nothing before it has come', () => {
		expect(traceOf(preview, 'private')?.claimed).toEqual(['status']);
		expect(traceOf(preview, 'evenings')?.failed).toEqual(['time']);
		expect(traceOf(preview, 'new rule')).toBeUndefined();
		expect(traceOf(null, 'private')).toBeUndefined();
	});
});
