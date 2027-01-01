// Status automation by rules: VRCXD's own, beside the original's Auto Status (alone / company).
// The server stores, checks and applies the rules (server/Common/Features/StatusAutomation); what
// is here is the editor's logic: making and ordering rules, the checks the server would refuse a
// save for, and reading the server's preview. No original counterpart.

export type StatusRuleConditions = {
	/** "HH:mm" each; an end before the start crosses midnight. */
	timeStart?: string | null;
	timeEnd?: string | null;
	/** 0 (Sunday) to 6 (Saturday); empty is every day. */
	weekdays: number[];
	gameRunning?: boolean | null;
	inInstance?: boolean | null;
	instanceTypes: string[];
	groupIds: string[];
	minPlayers?: number | null;
	maxPlayers?: number | null;
	minFriends?: number | null;
	maxFriends?: number | null;
	friendIds: string[];
	/** "friend:group_N" or "local:Name", the original's group keys. */
	friendGroups: string[];
	/** "world:worlds1" or "local:Name". */
	worldGroups: string[];
};

export type StatusRule = {
	id: string;
	name: string;
	enabled: boolean;
	priority: number;
	stopProcessing: boolean;
	conditions: StatusRuleConditions;
	status?: string | null;
	statusDescription?: string | null;
	inviteAutoReply?: boolean | null;
};

export type StatusRuleOrder = 'contextFirst' | 'timeFirst';
export type RuleList = 'time' | 'context';

// GET/PUT /1/accounts/{id}/status-automation
export type StatusAutomationSettings = {
	enabled: boolean;
	timeZone: string;
	order: StatusRuleOrder;
	timeRules: StatusRule[];
	contextRules: StatusRule[];
};

export type StatusClaim<T> = { value: T; ruleId: string; ruleName: string };
export type StatusRuleTrace = { id: string; list: RuleList; outcome: 'disabled' | 'notReached' | 'failed' | 'matched'; failed: string[]; claimed: string[] };

// POST /1/accounts/{id}/status-automation/preview
export type StatusAutomationPreview = {
	evaluation: {
		status?: StatusClaim<string> | null;
		statusDescription?: StatusClaim<string> | null;
		inviteAutoReply?: StatusClaim<boolean> | null;
		rules: StatusRuleTrace[];
		localTime: string;
		weekday: number;
		timeZone: string;
	};
	context: {
		gameRunning: boolean;
		location?: string | null;
		worldId?: string | null;
		instanceType?: string | null;
		groupId?: string | null;
		players: number;
		friends: number;
	};
	currentStatus: string;
	currentStatusDescription: string;
	active: boolean;
	overridden: boolean;
	baselineStatus?: string | null;
	baselineStatusDescription?: string | null;
};

/** The statuses a rule may set, in the order of the original's status menu. */
export const RULE_STATUSES = ['join me', 'active', 'ask me', 'busy'] as const;
/** The instance type keys of the original's Auto Status dialog. */
export const RULE_INSTANCE_TYPES = ['invite', 'invite+', 'friends', 'friends+', 'public', 'groupPublic', 'groupPlus', 'groupOnly'] as const;
/** The server's limits (StatusAutomationStore), checked here first so the editor can say what is wrong. */
export const MAX_RULES = 32;
export const MAX_RULE_NAME = 64;
/** VRChat's limit for a status description, which the original's inputs enforce too. */
export const MAX_STATUS_DESCRIPTION = 32;
export const MAX_COUNT = 1000;

export const emptyConditions = (): StatusRuleConditions => ({ weekdays: [], instanceTypes: [], groupIds: [], friendIds: [], friendGroups: [], worldGroups: [] });

export const emptySettings = (): StatusAutomationSettings => ({ enabled: false, timeZone: '', order: 'contextFirst', timeRules: [], contextRules: [] });

/** What the server sent with every field the editor reads present: it leaves out what is null. */
export function normalizeSettings(settings: Partial<StatusAutomationSettings> | null | undefined): StatusAutomationSettings {
	const rule = (r: Partial<StatusRule>): StatusRule => ({
		id: r.id ?? '',
		name: r.name ?? '',
		enabled: r.enabled ?? true,
		priority: r.priority ?? 0,
		stopProcessing: r.stopProcessing ?? false,
		conditions: { ...emptyConditions(), ...r.conditions },
		status: r.status ?? null,
		statusDescription: r.statusDescription ?? null,
		inviteAutoReply: r.inviteAutoReply ?? null
	});
	return {
		enabled: settings?.enabled ?? false,
		timeZone: settings?.timeZone ?? '',
		order: settings?.order === 'timeFirst' ? 'timeFirst' : 'contextFirst',
		timeRules: renumber((settings?.timeRules ?? []).map(rule)),
		contextRules: renumber((settings?.contextRules ?? []).map(rule))
	};
}

/**
 * The zone the windows are read in: the account's once it has one, else the browser's, which is
 * what the rules are first saved with.
 */
export const withTimeZone = (settings: StatusAutomationSettings, browserZone: string): StatusAutomationSettings =>
	settings.timeZone ? settings : { ...settings, timeZone: browserZone || 'UTC' };

/** The zones the picker offers: the browser's list, with the chosen one and UTC always in it. */
export function timeZoneOptions(supported: string[], chosen: string): string[] {
	const zones = new Set(supported);
	zones.add('UTC');
	if (chosen) zones.add(chosen);
	return [...zones].sort((a, b) => a.localeCompare(b));
}

/** The rules in the order the server asks them: by priority, equal priorities in list order. */
export const ordered = (rules: StatusRule[]): StatusRule[] =>
	rules.map((rule, index) => ({ rule, index })).sort((a, b) => a.rule.priority - b.rule.priority || a.index - b.index).map((r) => r.rule);

/** The same rules with priorities 0, 1, 2 in that order, so the list the user sees is the order that runs. */
export const renumber = (rules: StatusRule[]): StatusRule[] => ordered(rules).map((rule, priority) => (rule.priority === priority ? rule : { ...rule, priority }));

/** Moves a rule one place up (-1) or down (1); the ends stay where they are. */
export function moveRule(rules: StatusRule[], id: string, by: -1 | 1): StatusRule[] {
	const list = ordered(rules);
	const from = list.findIndex((r) => r.id === id);
	const to = from + by;
	if (from < 0 || to < 0 || to >= list.length) return renumber(rules);
	[list[from], list[to]] = [list[to], list[from]];
	return list.map((rule, priority) => ({ ...rule, priority }));
}

export const removeRule = (rules: StatusRule[], id: string): StatusRule[] => renumber(rules.filter((r) => r.id !== id));

export const replaceRule = (rules: StatusRule[], rule: StatusRule): StatusRule[] => rules.map((r) => (r.id === rule.id ? rule : r));

/**
 * A rule to start from, last in its list: a time rule for the evening, a context rule for being
 * in an instance. Both set Do Not Disturb, the commonest reason to want one.
 */
export function newRule(list: RuleList, rules: StatusRule[], id: string, name: string): StatusRule {
	const conditions = emptyConditions();
	if (list === 'time') Object.assign(conditions, { timeStart: '18:00', timeEnd: '23:00' });
	else conditions.inInstance = true;
	return { id, name, enabled: true, priority: rules.length, stopProcessing: false, conditions, status: 'busy', statusDescription: null, inviteAutoReply: null };
}

export type RuleProblem = 'nothingSet' | 'descriptionTooLong' | 'nameTooLong' | 'timeIncomplete' | 'timeNeeded' | 'playersRange' | 'friendsRange' | 'countRange';

const hasTime = (c: StatusRuleConditions) => !!c.timeStart && !!c.timeEnd;

/** Why the server would refuse this rule; null when it would take it. */
export function ruleProblem(rule: StatusRule, list: RuleList): RuleProblem | null {
	const c = rule.conditions;
	if (rule.name.trim().length > MAX_RULE_NAME) return 'nameTooLong';
	if (rule.status == null && rule.statusDescription == null && rule.inviteAutoReply == null) return 'nothingSet';
	if ((rule.statusDescription ?? '').length > MAX_STATUS_DESCRIPTION) return 'descriptionTooLong';
	if (!!c.timeStart !== !!c.timeEnd) return 'timeIncomplete';
	if (list === 'time' && !hasTime(c) && c.weekdays.length === 0) return 'timeNeeded';
	const counts = [c.minPlayers, c.maxPlayers, c.minFriends, c.maxFriends];
	if (counts.some((n) => n != null && (!Number.isInteger(n) || n < 0 || n > MAX_COUNT))) return 'countRange';
	if (c.minPlayers != null && c.maxPlayers != null && c.minPlayers > c.maxPlayers) return 'playersRange';
	if (c.minFriends != null && c.maxFriends != null && c.minFriends > c.maxFriends) return 'friendsRange';
	return null;
}

/** The first rule the server would refuse, and why; null when the settings can be saved. */
export function settingsProblem(settings: StatusAutomationSettings): { ruleId: string; problem: RuleProblem } | 'tooManyRules' | null {
	if (settings.timeRules.length > MAX_RULES || settings.contextRules.length > MAX_RULES) return 'tooManyRules';
	for (const [list, rules] of [['time', settings.timeRules], ['context', settings.contextRules]] as const) {
		for (const rule of ordered(rules)) {
			const problem = ruleProblem(rule, list);
			if (problem) return { ruleId: rule.id, problem };
		}
	}
	return null;
}

/** What is sent: priorities in list order, names trimmed, and a time rule with only its time conditions, as the server asks. */
export function saveBody(settings: StatusAutomationSettings): StatusAutomationSettings {
	const timeOnly = (rule: StatusRule): StatusRule => ({
		...rule,
		conditions: { ...emptyConditions(), timeStart: rule.conditions.timeStart || null, timeEnd: rule.conditions.timeEnd || null, weekdays: [...rule.conditions.weekdays].sort((a, b) => a - b) }
	});
	const tidy = (rule: StatusRule): StatusRule => ({ ...rule, name: rule.name.trim() });
	return { ...settings, timeRules: renumber(settings.timeRules).map(tidy).map(timeOnly), contextRules: renumber(settings.contextRules).map(tidy) };
}

/** The lists in the order the server asks them. */
export const listsInOrder = (order: StatusRuleOrder): RuleList[] => (order === 'timeFirst' ? ['time', 'context'] : ['context', 'time']);

/** What the preview says became of one rule; undefined before a preview has come or for a rule it does not know. */
export const traceOf = (preview: StatusAutomationPreview | null, ruleId: string): StatusRuleTrace | undefined => preview?.evaluation.rules.find((r) => r.id === ruleId);

/** Toggles a weekday, kept sorted. */
export const toggleWeekday = (days: number[], day: number): number[] => (days.includes(day) ? days.filter((d) => d !== day) : [...days, day].sort((a, b) => a - b));

/** A count typed into a field: empty is "not asked", anything else a whole number within the server's limits. */
export function parseCount(text: string): number | null {
	const trimmed = text.trim();
	if (!trimmed) return null;
	const value = Math.floor(Number(trimmed));
	if (!Number.isFinite(value)) return null;
	return Math.min(Math.max(value, 0), MAX_COUNT);
}

/** Whether the draft differs from what is stored, by what would be sent. */
export const isDirty = (draft: StatusAutomationSettings, stored: StatusAutomationSettings): boolean => JSON.stringify(saveBody(draft)) !== JSON.stringify(saveBody(stored));
