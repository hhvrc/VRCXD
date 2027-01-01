import { m } from '#lib/paraglide/messages.js';

// The rules for the user's own game log lines (upstream issue #1974): what the agent's
// `custom_logs.rs` reads from `customLogs` in its settings file, checked and tried out here the same
// way. The agent is the one that decides; `custom-logs.test.ts` holds the limits and lists below to
// its source. Nothing here is sent anywhere: the rules reach the PC as a file the user carries.

const PREFIX = 'Custom: ';
export const MAX_RULES = 32;
export const MAX_PATTERN_CHARS = 200;
export const MAX_ANY_WORDS = 4;
export const MIN_LITERAL = 3;
export const MAX_DELAY_SECONDS = 24 * 60 * 60;
export const MAX_BOUND = 1e15;
export const MAX_MESSAGE_BYTES = 4096;
export const MAX_OUTPUT_CHARS = 256;
export const MAX_PER_SECOND = 20;

/** How messages VRChat itself writes start: the tag in brackets, or the text. */
export const VRCHAT_TAGS = [
	'API',
	'AVProVideo',
	'Always',
	'AssetBundleDownloadManager',
	'AvatarScalingSettings',
	'Behaviour',
	'DataCache',
	'EOSManager',
	'EconomyStoreManager',
	'Image Download',
	'LoadingScreenManager',
	'LoadingSequence',
	'ModerationManager',
	'MyInstance',
	'Network Processing',
	'NetworkProcessing',
	'Performance Stats',
	'PortalManager',
	'Purchasing',
	'SettingsManager',
	'SharingManager',
	'SteamManager',
	'StickersManager',
	'String Download',
	'TextureManagement',
	'UIColorPaletteManager',
	'UserInfoLogger',
	'VRC Camera',
	'VRCX',
	'VRCX-World',
	'Video Playback',
	'VrcLinkingAreaTracker',
	'WebsocketPipeline'
];
export const VRCHAT_STARTS = [
	'[Authentication',
	'Attempted to ',
	'Received Notification:',
	'Received location:',
	'Remove notification',
	'Removed player',
	'Saving Avatar',
	'Telemetry:',
	'User Authenticated:',
	'VP ',
	'VRCApplication:',
	'uSpeak'
];
/** Text no event may hold, in lower case. */
export const PRIVATE = [
	':/',
	':\\',
	'/home/',
	'wrld_',
	'nonce(',
	'authcookie',
	'bearer',
	'password',
	'passwd',
	'secret',
	'token',
	'apikey',
	'api_key'
];
const JWT_START = 'eyJ';

/** A rule as the editor holds it. Without a delay the agent waits one second. */
export interface CustomLogRule {
	world: string;
	pattern: string;
	delaySeconds: number | null;
}

export type RuleProblem = 'world' | 'delay' | 'long' | 'any_words' | 'literal' | 'range_space' | 'range' | 'two_slots' | 'characters';

type Slot = 'any' | { min: number; max: number };
type Word = string | { before: string; slot: Slot; after: string };
interface Rule {
	index: number;
	world: string;
	words: Word[];
	delay: number;
}

class PatternError extends Error {
	constructor(readonly problem: RuleProblem) {
		super(problem);
	}
}

// Rust's `split_whitespace`: `\s` differs from it on U+0085 and U+FEFF.
const splitWords = (text: string) => text.split(/\p{White_Space}+/u).filter(Boolean);

/** A plain decimal number, as the agent takes one: not `+1`, `1.` or `1e5`. */
const number = (text: string) => (/^-?\d+(\.\d+)?$/.test(text) ? Number(text) : null);

/** The text without Unity's `<color=...>` and `</color>`. */
function withoutColorTags(text: string): string {
	let out = '';
	let rest = text;
	for (let at = rest.indexOf('<'); at >= 0; at = rest.indexOf('<')) {
		out += rest.slice(0, at);
		rest = rest.slice(at);
		const isColor = rest.startsWith('<color=') || rest.startsWith('</color>');
		const end = isColor ? rest.indexOf('>') : -1;
		if (end < 0) out += '<';
		rest = rest.slice(end < 0 ? 1 : end + 1);
	}
	return out + rest;
}

/** The first placeholder in a word: the text before it, what it takes and the text after it. */
function findSlot(word: string): { before: string; slot: Slot; after: string } | null {
	const any = word.indexOf('[#]');
	for (let at = word.indexOf('('); at >= 0 && (any < 0 || at < any); at = word.indexOf('(', at + 1)) {
		const comma = word.indexOf(',', at);
		if (comma < 0) break;
		const min = number(word.slice(at + 1, comma));
		if (min === null) continue;
		if (comma === word.length - 1) throw new PatternError('range_space');
		const close = word.indexOf(')', comma);
		const max = close < 0 ? null : number(word.slice(comma + 1, close));
		if (max === null) continue;
		if (min > max || Math.abs(min) > MAX_BOUND || Math.abs(max) > MAX_BOUND) throw new PatternError('range');
		return { before: word.slice(0, at), slot: { min, max }, after: word.slice(close + 1) };
	}
	return any < 0 ? null : { before: word.slice(0, any), slot: 'any', after: word.slice(any + 3) };
}

function readWord(word: string): Word {
	const found = findSlot(word);
	if (!found) return word;
	if (findSlot(found.after)) throw new PatternError('two_slots');
	return found;
}

function readPattern(pattern: string): Word[] {
	// Half a character is valid in JSON here but not to the agent, which would then read its whole
	// settings file as an empty one.
	if (/\p{Surrogate}/u.test(pattern)) throw new PatternError('characters');
	if ([...pattern].length > MAX_PATTERN_CHARS) throw new PatternError('long');
	const words = splitWords(withoutColorTags(pattern)).map(readWord);
	if (words.filter((word) => typeof word !== 'string' && word.slot === 'any').length > MAX_ANY_WORDS) throw new PatternError('any_words');
	const long = (word: string) => (word.match(/[\p{Alphabetic}\p{N}]/gu)?.length ?? 0) >= MIN_LITERAL;
	if (!words.some((word) => typeof word === 'string' && long(word))) throw new PatternError('literal');
	return words;
}

function readRule(rule: CustomLogRule, index: number): Rule {
	if (!/^wrld_[A-Za-z0-9_-]+$/.test(rule.world)) throw new PatternError('world');
	// An emptied number input holds null, or undefined before anything was typed.
	const delay = rule.delaySeconds ?? 1;
	if (!Number.isInteger(delay) || delay < 0 || delay > MAX_DELAY_SECONDS) throw new PatternError('delay');
	return { index, world: rule.world, words: readPattern(rule.pattern), delay };
}

/** Why the agent would leave a rule out, or null when it would use it. */
export function ruleProblem(rule: CustomLogRule): RuleProblem | null {
	try {
		readRule(rule, 0);
		return null;
	} catch (err) {
		if (err instanceof PatternError) return err.problem;
		throw err;
	}
}

export function ruleProblemText(problem: RuleProblem): string {
	switch (problem) {
		case 'world':
			return m.view_settings_custom_logs_problem_world();
		case 'delay':
			return m.view_settings_custom_logs_problem_delay({ max: MAX_DELAY_SECONDS });
		case 'long':
			return m.view_settings_custom_logs_problem_long({ max: MAX_PATTERN_CHARS });
		case 'any_words':
			return m.view_settings_custom_logs_problem_any_words({ max: MAX_ANY_WORDS });
		case 'literal':
			return m.view_settings_custom_logs_problem_literal({ min: MIN_LITERAL });
		case 'range_space':
			return m.view_settings_custom_logs_problem_range_space();
		case 'range':
			return m.view_settings_custom_logs_problem_range();
		case 'two_slots':
			return m.view_settings_custom_logs_problem_two_slots();
		case 'characters':
			return m.view_settings_custom_logs_problem_characters();
	}
}

export type ImportResult = { rules: CustomLogRule[] } | { error: string };

const isObject = (value: unknown): value is Record<string, unknown> => typeof value === 'object' && value !== null && !Array.isArray(value);

function parseJson(text: string): unknown {
	try {
		return JSON.parse(text);
	} catch {
		return undefined;
	}
}

/**
 * Reads `customLogs` from pasted or loaded text: the list itself, an object that holds it, or the
 * `"customLogs": [...]` line as it stands in the settings file. Everything else in a whole settings
 * file is dropped here, and no error quotes the text, which may hold the PC's credentials.
 *
 * A rule whose fields the agent could not read stops the import, so that a misspelt field is not
 * lost silently; one with a wrong pattern or world comes in to be corrected in the editor.
 */
export function importCustomLogs(text: string): ImportResult {
	const trimmed = text.trim();
	const value = parseJson(trimmed) ?? (trimmed.startsWith('"customLogs"') ? parseJson(`{${trimmed.replace(/,$/, '')}}`) : undefined);
	if (value === undefined) return { error: m.view_settings_custom_logs_import_not_json() };
	const list = isObject(value) ? value.customLogs : value;
	if (!Array.isArray(list)) return { error: m.view_settings_custom_logs_import_no_list() };
	if (list.length > MAX_RULES) return { error: m.view_settings_custom_logs_too_many({ max: MAX_RULES }) };
	const rules: CustomLogRule[] = [];
	for (const [i, item] of list.entries()) {
		const known = isObject(item) && Object.keys(item).every((key) => ['world', 'pattern', 'delaySeconds'].includes(key));
		if (!known || typeof item.world !== 'string' || typeof item.pattern !== 'string' || !['number', 'undefined'].includes(typeof item.delaySeconds)) {
			return { error: m.view_settings_custom_logs_import_rule({ number: i + 1 }) };
		}
		rules.push({ world: item.world, pattern: item.pattern, delaySeconds: (item.delaySeconds as number | undefined) ?? null });
	}
	return { rules };
}

/** The rules as the settings file holds them, and nothing else. */
export function exportCustomLogs(rules: CustomLogRule[]): { customLogs: { world: string; pattern: string; delaySeconds?: number }[] } {
	return {
		customLogs: rules.map(({ world, pattern, delaySeconds }) => (delaySeconds == null ? { world, pattern } : { world, pattern, delaySeconds }))
	};
}

/** The same as the one line to put beside the settings already in the file, without the braces. */
export function customLogsMember(rules: CustomLogRule[]): string {
	return `"customLogs": ${JSON.stringify(exportCustomLogs(rules).customLogs, null, 2).replaceAll('\n', '\n  ')}`;
}

function wordMatches(pattern: Word, word: string): boolean {
	if (typeof pattern === 'string') return pattern === word;
	const { before, slot, after } = pattern;
	if (!word.startsWith(before) || !word.slice(before.length).endsWith(after)) return false;
	const value = word.slice(before.length, word.length - after.length);
	if (slot === 'any') return value !== '';
	const n = number(value);
	return n !== null && slot.min <= n && n <= slot.max;
}

function isVrchatsOwn(message: string): boolean {
	const tag = /^\[([^\]]*)\]/.exec(message)?.[1];
	return (tag !== undefined && VRCHAT_TAGS.includes(tag)) || VRCHAT_STARTS.some((start) => message.startsWith(start));
}

/** The matched words as they are sent; null when they hold what must not be. */
function output(words: string[]): string | null {
	const text = words.join(' ').replace(/\p{Cc}/gu, '');
	const lower = text.toLowerCase();
	if (text.includes(JWT_START) || PRIVATE.some((secret) => lower.includes(secret))) return null;
	const chars = [...text];
	return PREFIX + (chars.length > MAX_OUTPUT_CHARS ? `${chars.slice(0, MAX_OUTPUT_CHARS).join('')}\u2026` : text);
}

export type PreviewOutcome =
	| { kind: 'event'; rule: number; text: string }
	| { kind: 'delayed' | 'private' | 'flood'; rule: number }
	| { kind: 'no_match' | 'other_world' | 'vrchat' | 'long' | 'continuation' };
export type PreviewLine = { line: string } & PreviewOutcome;

export function previewText(outcome: PreviewOutcome): string {
	switch (outcome.kind) {
		case 'event':
			return outcome.text;
		case 'delayed':
			return m.view_settings_custom_logs_preview_delayed({ number: outcome.rule + 1 });
		case 'private':
			return m.view_settings_custom_logs_preview_private({ number: outcome.rule + 1 });
		case 'flood':
			return m.view_settings_custom_logs_preview_flood({ max: MAX_PER_SECOND });
		case 'no_match':
			return m.view_settings_custom_logs_preview_no_match();
		case 'other_world':
			return m.view_settings_custom_logs_preview_other_world();
		case 'vrchat':
			return m.view_settings_custom_logs_preview_vrchat();
		case 'long':
			return m.view_settings_custom_logs_preview_long({ max: MAX_MESSAGE_BYTES });
		case 'continuation':
			return m.view_settings_custom_logs_preview_continuation();
	}
}

const bytes = (text: string) => new TextEncoder().encode(text).length;
/** Where the message starts in a line of VRChat's log. */
const OFFSET = 34;

/** A line of VRChat's log as its time in seconds and its message; null for any other text. */
function logLine(line: string): { at: number; message: string } | null {
	const stamp = /^(\d{4})\.(\d\d)\.(\d\d) (\d\d):(\d\d):(\d\d)/.exec(line)?.slice(1).map(Number);
	if (!stamp || line[31] !== '-' || bytes(line) <= 36) return null;
	const [year, month, day, hour, minute, second] = stamp;
	return { at: Date.UTC(year, month - 1, day, hour, minute, second) / 1000, message: line.slice(OFFSET) };
}

/** The lines of a sample the preview looks at; a whole log would be worked through on every key. */
export const MAX_PREVIEW_LINES = 200;

export const sampleLines = (sample: string) => sample.split(/\r?\n/).filter((line) => line.trim());

/**
 * What the agent would make of a sample, one outcome per line. The sample is either lines of the log
 * with their times, where delays and the limit per second count and lines without a time belong to
 * the line before, or bare messages, each taken by itself. It starts in `world`, and the lines for
 * joining and leaving a world are followed.
 *
 * The lines the agent's own parsers read never reach a rule. Those parsers are not repeated here:
 * only the ones that start as VRChat's own do are told apart.
 */
export function previewCustomLogs(rules: CustomLogRule[], world: string, sample: string): PreviewLine[] {
	const usable = rules.slice(0, MAX_RULES).flatMap((rule, index) => (ruleProblem(rule) ? [] : [readRule(rule, index)]));
	const lines = sampleLines(sample).slice(0, MAX_PREVIEW_LINES);
	const timed = lines.some((line) => logLine(line));
	const last = new Map<number, number>();
	let here = world;
	let second = { at: NaN, count: 0 };

	const outcome = (line: string): PreviewOutcome => {
		const parsed = logLine(line);
		if (timed && !parsed) return { kind: 'continuation' };
		const at = parsed?.at;
		const message = parsed?.message ?? line;
		const joining = '[Behaviour] Joining ';
		if (message.startsWith(`${joining}wrld_`)) here = message.slice(joining.length).split(':')[0];
		else if (message.startsWith('[Behaviour] OnLeftRoom')) here = '';

		if (bytes(message) > MAX_MESSAGE_BYTES) return { kind: 'long' };
		const plain = withoutColorTags(message);
		if (isVrchatsOwn(plain.replace(/^\p{White_Space}+/u, ''))) return { kind: 'vrchat' };
		const local = usable.filter((rule) => rule.world === here);
		if (!local.length) return { kind: 'other_world' };

		const words = splitWords(plain);
		for (const { index, words: pattern, delay } of local) {
			const start = words.findIndex((_, i) => i + pattern.length <= words.length && pattern.every((word, j) => wordMatches(word, words[i + j])));
			if (start < 0) continue;
			const before = last.get(index);
			if (at !== undefined && before !== undefined && before <= at && at < before + delay) return { kind: 'delayed', rule: index };
			const text = output(words.slice(start, start + pattern.length));
			if (text === null) return { kind: 'private', rule: index };
			if (at !== undefined) {
				const count = second.at === at ? second.count : 0;
				if (count >= MAX_PER_SECOND) return { kind: 'flood', rule: index };
				second = { at, count: count + 1 };
				last.set(index, at);
			}
			return { kind: 'event', rule: index, text };
		}
		return { kind: 'no_match' };
	};
	return lines.map((line) => ({ line, ...outcome(line) }));
}
