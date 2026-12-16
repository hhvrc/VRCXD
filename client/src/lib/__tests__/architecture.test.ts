import { readdirSync, readFileSync } from 'node:fs';
import { join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, test } from 'vitest';

// The ratchet for the target architecture (AGENTS.md): a feature that has a live store is read
// from the store, and components and pages do not ask the REST client for it themselves. What
// still does is listed below; the list may only shrink, and nothing new may join it.

const src = fileURLToPath(new URL('../../', import.meta.url));

function svelteFiles(dir: string): string[] {
	return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
		const path = join(dir, entry.name);
		if (entry.isDirectory()) return svelteFiles(path);
		return entry.name.endsWith('.svelte') ? [path] : [];
	});
}

/**
 * A feature that has a live-topic store, and the REST paths a component may not request for it.
 * `paths` finds a path segment (its first group is what a violation is named by); a match whose
 * line up to there ends in `elsewhere` is something else that only looks like it.
 */
type StoreFeature = { name: string; paths: RegExp; elsewhere?: RegExp };

const storeFeatures: StoreFeature[] = [
	{
		// The friends feature's REST paths (server/API/Controller/Friends), as `friends`, `friend-log`
		// or `friend-requests` at the start of a path segment. Other features' routes that merely end
		// in /friends (the hot world's friends, the tools export) are not the feature. Its requests
		// live in lib/people/friends-api.ts; the list itself comes from the friends topic.
		name: 'friends',
		paths: /\/(friends|friend-log|friend-requests)(?=[/'"`?])/g,
		elsewhere: /(\/tools|hot-worlds\/[^'"`]*)$/
	},
	{
		// The notifications list, which the notifications topic carries (notificationCenter) and
		// lib/notifications/notifications-api.ts reads the older log of. Only the list is the store's:
		// what a component does to one notification (`/notifications/{id}/accept`, `/see-all`) is a
		// write whose result comes back as the topic's delta.
		name: 'notifications',
		paths: /\/(notifications)(?=['"`?])/g
	},
	{
		// The instance the game is in and its players, which the current_instance topic carries
		// (CurrentInstanceView). The Player List page has the same name as the REST path, so a link
		// or a navigation to the page, and its file under routes, are not requests.
		name: 'current instance',
		paths: /\/(player-list)(?=[/'"`?])/g,
		elsewhere: /(\bhref=\{?["'`]|\bgoto\(\s*["'`]|\broutes)$/
	},
	{
		// The game log list, which the game_log topic carries (gameLogTopic) and
		// lib/activity/game-log-api.ts reads the filtered and older rows of. Only the list is the
		// store's: the sessions view (`/game-log/sessions`) and hiding a row (`/game-log/{key}`) are
		// not. The page has the same name as the path, so a link or a navigation to it is not a request.
		name: 'game log',
		paths: /\/(game-log)(?=['"`?])/g,
		elsewhere: /(\bhref=\{?["'`]|\bgoto\(\s*["'`]|\broutes)$/
	},
	{
		// The feed list, which the feed topic carries (feedTopic) and lib/activity/feed-api.ts reads
		// the older and filtered rows of. The page has the same name as the path, so a link or a
		// navigation to it is not a request.
		name: 'feed',
		paths: /\/(feed)(?=['"`?])/g,
		elsewhere: /(\bhref=\{?["'`]|\bgoto\(\s*["'`]|\broutes)$/
	}
];

function storeRequests(feature: StoreFeature, source: string): string[] {
	const found: string[] = [];
	for (const line of source.split('\n')) {
		// A path is often built on one line and requested on another, so every line counts but comments.
		if (/^\s*(\/\/|\*|\/\*|<!--)/.test(line)) continue;
		for (const match of line.matchAll(feature.paths)) {
			if (feature.elsewhere?.test(line.slice(0, match.index))) continue;
			found.push(match[1]);
		}
	}
	return found;
}

const [friends, notifications, currentInstance, gameLog, feed] = storeFeatures;

/**
 * Violations that predate the rule, as "file: path segment". There are none left for any feature.
 * Never add a line to make a change pass.
 */
const notYetMoved: string[] = [];

function violations(): string[] {
	const found = new Set<string>();
	for (const dir of ['lib/components', 'routes']) {
		for (const file of svelteFiles(join(src, dir))) {
			const name = relative(src, file).replaceAll('\\', '/');
			const source = readFileSync(file, 'utf8');
			for (const feature of storeFeatures) {
				for (const segment of storeRequests(feature, source)) found.add(`${name}: ${segment}`);
			}
		}
	}
	return [...found].sort();
}

describe('architecture ratchet', () => {
	test('the scan sees a friends request and leaves other features alone', () => {
		expect(storeRequests(friends, "const a = await api.get<Friend[]>(accountPath(owner, '/friends'));")).toEqual(['friends']);
		expect(storeRequests(friends, 'await api.delete(`${userPath}/friend-requests/${id}`);')).toEqual(['friend-requests']);
		expect(storeRequests(friends, "await api.get(ownPath('/friend-log'), { limit: 50 });")).toEqual(['friend-log']);
		expect(storeRequests(friends, 'const base = `${userPath}/friend-requests/${encodedId}`;')).toEqual(['friend-requests']);
		expect(storeRequests(friends, '// The original over GET /1/accounts/{id}/friends/details.')).toEqual([]);
		expect(storeRequests(friends, "await api.get(ownPath('/tools/friends'));")).toEqual([]);
		expect(storeRequests(friends, 'await api.get(ownPath(`/hot-worlds/${id}/friends`));')).toEqual([]);
		expect(storeRequests(friends, "'friends-locations': () => import('../routes/friends-locations/+page.svelte'),")).toEqual([]);
	});

	test('the scan sees the notifications list read and leaves the actions on one notification alone', () => {
		expect(storeRequests(notifications, "const page = await api.get<PagedResult<Notification>>(accountPath(account, '/notifications'), { page: 1 });")).toEqual(['notifications']);
		expect(storeRequests(notifications, 'const rows = await api.get(`${accountPath(account)}/notifications?pageSize=25`);')).toEqual(['notifications']);
		expect(storeRequests(notifications, 'const path = (n: Notification) => accountPath(account, `/notifications/${encodeURIComponent(n.id)}`);')).toEqual([]);
		expect(storeRequests(notifications, "await api.post(accountPath(account, '/notifications/see-all'), {});")).toEqual([]);
		expect(storeRequests(notifications, "goto('/notification');")).toEqual([]);
		expect(storeRequests(notifications, "import { notificationCenter } from '#lib/notifications/notification-center.svelte.js';")).toEqual([]);
	});

	test('the scan sees a player list request and leaves the page of that name alone', () => {
		expect(storeRequests(currentInstance, "const players = await api.get<PlayerList>(accountPath(account, '/player-list'));")).toEqual(['player-list']);
		expect(storeRequests(currentInstance, "api.get(ownPath('/player-list')).then((p) => (players = p));")).toEqual(['player-list']);
		expect(storeRequests(currentInstance, 'const path = `${accountPath(owner)}/player-list`;')).toEqual(['player-list']);
		expect(storeRequests(currentInstance, 'const path = `/1/accounts/${id}/player-list?photon=true`;')).toEqual(['player-list']);
		expect(storeRequests(currentInstance, '<WidgetHeader title={m.dashboard_widget_instance()} icon="ri-group-3-line" href="/player-list">')).toEqual([]);
		expect(storeRequests(currentInstance, "goto('/player-list');")).toEqual([]);
		expect(storeRequests(currentInstance, "'player-list': () => import('../../../routes/player-list/+page.svelte'),")).toEqual([]);
		expect(storeRequests(currentInstance, '// The topic replaces GET /1/accounts/{id}/player-list.')).toEqual([]);
	});

	test('the scan sees the game log list read and leaves the sessions view, hiding a row and the page alone', () => {
		expect(storeRequests(gameLog, "rows = await api.get<GameLogRow[]>(accountPath(account, '/game-log'), { types: '', limit: 500 });")).toEqual(['game-log']);
		expect(storeRequests(gameLog, 'const rows = await api.get(`${accountPath(account)}/game-log?limit=500`);')).toEqual(['game-log']);
		expect(storeRequests(gameLog, "return api.get<SessionsPage>(ownPath('/game-log/sessions'), params);")).toEqual([]);
		expect(storeRequests(gameLog, 'await api.delete(ownPath(`/game-log/${encodeURIComponent(row.key)}`));')).toEqual([]);
		expect(storeRequests(gameLog, '<WidgetHeader title={m.dashboard_widget_game_log()} icon="ri-history-line" href="/game-log">')).toEqual([]);
		expect(storeRequests(gameLog, "goto('/game-log');")).toEqual([]);
	});

	test('the scan sees the feed list read and leaves the page of that name alone', () => {
		expect(storeRequests(feed, "rows = await api.get<FeedEntry[]>(accountPath(account, '/feed'), { types: '', limit: 500 });")).toEqual(['feed']);
		expect(storeRequests(feed, 'const rows = await api.get(`${accountPath(account)}/feed?limit=500`);')).toEqual(['feed']);
		expect(storeRequests(feed, '<WidgetHeader title={m.dashboard_widget_feed()} icon="ri-rss-line" href="/feed">')).toEqual([]);
		expect(storeRequests(feed, "goto('/feed');")).toEqual([]);
		expect(storeRequests(feed, "'feed': () => import('../../../routes/feed/+page.svelte'),")).toEqual([]);
	});

	test('a request planted in a component is a violation of its feature only', () => {
		const planted = "<script lang=\"ts\">\n\tonMount(async () => (players = await api.get(ownPath('/player-list'))));\n</script>\n<a href=\"/player-list\">Players</a>";
		expect(storeFeatures.map((feature) => storeRequests(feature, planted))).toEqual([[], [], ['player-list'], [], []]);
	});

	test('no component or page newly asks the REST client for a feature that has a store', () => {
		expect(violations().filter((v) => !notYetMoved.includes(v))).toEqual([]);
	});

	test('the allow-list holds only what still violates', () => {
		const now = violations();
		expect(notYetMoved.filter((v) => !now.includes(v))).toEqual([]);
	});
});

// A second ratchet, for errors nobody hears about: a `.catch` that drops what it caught, with or
// without a stand-in value, and a `catch` block with nothing but a comment in it. On something
// the user asked for that is a click that silently does nothing; such failures go to `toastError`
// (lib/helpers/feedback.ts) or to the error text the component already shows. What the code
// did when the rule came is counted per file below; a count may only go down.

function sourceFiles(dir: string): string[] {
	return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
		const path = join(dir, entry.name);
		const name = relative(src, path).replaceAll('\\', '/');
		// Generated code is not ours to fix, and tests swallow on purpose.
		if (entry.isDirectory()) return name === 'lib/gen' || name === 'lib/paraglide' || entry.name === '__tests__' ? [] : sourceFiles(path);
		return /\.(ts|svelte)$/.test(entry.name) && !entry.name.endsWith('.test.ts') ? [path] : [];
	});
}

/** Nothing, or only comments: a comment says why the error is dropped, it does not report it. */
const nothing = String.raw`(?:\s|//[^\n]*|/\*[\s\S]*?\*/)*`;
const swallows = [
	// .catch(() => {}), .catch((err) => { /* why */ })
	new RegExp(String.raw`\.catch\(\s*(?:async\s*)?(?:\(\s*\w*\s*\)|\w+)\s*=>\s*\{${nothing}\}\s*\)`, 'g'),
	// .catch(() => null), .catch(() => []): the error becomes a value that looks like "none".
	/\.catch\(\s*(?:\(\s*\w*\s*\)|\w+)\s*=>\s*(?:null|undefined|void 0|\[\]|false)\s*\)/g,
	// catch {}, catch (err) {}, catch { /* why */ }
	new RegExp(String.raw`\bcatch\s*(?:\(\s*\w+\s*\))?\s*\{${nothing}\}`, 'g')
];

function swallowedErrors(source: string): number {
	return swallows.reduce((count, pattern) => count + [...source.matchAll(pattern)].length, 0);
}

/**
 * The swallowed errors that predate the rule, as file and count. Lower a count when you report
 * one of them, and delete the line at none; never raise a count or add a file to make a change
 * pass. A new best-effort case is written so that it says what it does with the error.
 */
const stillSwallowed: Record<string, number> = {
	// The socket, the session and the request layer itself: a failure here already shows as a
	// dropped connection, a login gate or the ApiError the caller gets.
	'lib/api/client.ts': 4,
	'lib/api/keepalive.ts': 1,
	'lib/api/live.svelte.ts': 1,
	'lib/api/primary-password.svelte.ts': 1,
	'lib/components/layout/app-sidebar.svelte': 1,
	'lib/components/layout/vrchat-login-gate.svelte': 2,

	// Browser storage and parsing, where the fallback is the default: a private window, a broken
	// stored value, a code `Intl` does not know.
	'lib/content/handle-store.ts': 1,
	'lib/nav/nav-layout.ts': 1,
	'lib/people/user-display.ts': 1,
	'lib/settings/settings-storage.ts': 2,
	'routes/charts-instance/+page.svelte': 1,
	'routes/charts-mutual/+page.svelte': 4,

	// The PC's agent not answering, which is the normal case when the PC is off.
	'lib/agent/bundle-cache.svelte.ts': 1,
	'lib/components/details/user/user-tabs.svelte.ts': 1,
	'lib/components/tools/registry-restore-prompt.svelte': 1,
	'lib/people/custom-tags.svelte.ts': 1,

	// Searches whose errors the original ignores too.
	'lib/components/group/group-store-tab.svelte': 1,

	// The gallery's dropped files: `runUpload` has already put the failure on the page.
	'routes/tools/gallery/+page.svelte': 1,

	// Reads that fill in part of a view (a count, a thumbnail, a name, a row of the feed) and
	// writes that follow from looking (marking seen). The view shows without them. These are the
	// ones to look at next: some hide a failure the user would want to know about.
	'lib/components/activity/game-log-sessions.svelte': 1,
	'lib/components/common/user-context-menu.svelte': 1,
	'lib/components/dialogs/store-check-dialogs.svelte': 1,
	'lib/components/favorites/favorite-button.svelte': 1,
	'lib/components/favorites/favorites-view.svelte': 3,
	'lib/components/group/group-roles.svelte': 2,
	'lib/components/instance/instance-info.svelte': 1,
	'lib/components/instance/instance-queue-toasts.svelte': 1,
	'lib/components/tools/calendar-dialog.svelte': 1,
	'lib/components/tools/moderation-reports-dialog.svelte': 1,
	'lib/instances/instance-launch.svelte.ts': 1,
	'lib/nav/direct-access.svelte.ts': 2,
	'lib/nav/quick-search.svelte.ts': 1,
	'lib/notifications/notification-center.svelte.ts': 1,
	'lib/people/friend-groups.ts': 1,
	'lib/people/names.svelte.ts': 1,
	'lib/people/sidebar-data.svelte.ts': 3,
	'lib/people/user-lookup.ts': 1
};

function swallowedByFile(): Record<string, number> {
	const found: Record<string, number> = {};
	for (const file of sourceFiles(src)) {
		const count = swallowedErrors(readFileSync(file, 'utf8'));
		if (count > 0) found[relative(src, file).replaceAll('\\', '/')] = count;
	}
	return found;
}

describe('swallowed-error ratchet', () => {
	test('the scan sees an error dropped and leaves a reported one alone', () => {
		expect(swallowedErrors('createAndSelfInvite(id).catch(() => {});')).toBe(1);
		expect(swallowedErrors('await save().catch((_err) => {\n\t// Best effort.\n});')).toBe(1);
		expect(swallowedErrors('const me = await api.get<Me>(path).catch(() => null);')).toBe(1);
		expect(swallowedErrors('const rows = await load().catch(() => []);')).toBe(1);
		expect(swallowedErrors('try {\n\tstore();\n} catch {\n\t// Private window.\n}')).toBe(1);
		expect(swallowedErrors('try { store(); } catch (err) {}')).toBe(1);
		expect(swallowedErrors('createAndSelfInvite(id).catch(toastError);')).toBe(0);
		expect(swallowedErrors('load().catch((err) => (error = ApiError.from(err).message));')).toBe(0);
		expect(swallowedErrors('try {\n\tstore();\n} catch (err) {\n\tfail(err);\n}')).toBe(0);
		expect(swallowedErrors('try {\n\tstore();\n} catch {\n\treturn fallback;\n}')).toBe(0);
	});

	test('no file swallows an error it did not swallow before', () => {
		const more = Object.entries(swallowedByFile())
			.filter(([file, count]) => count > (stillSwallowed[file] ?? 0))
			.map(([file, count]) => `${file}: ${count}, listed ${stillSwallowed[file] ?? 0}`);
		expect(more).toEqual([]);
	});

	test('the list counts only what is still swallowed', () => {
		const now = swallowedByFile();
		const stale = Object.entries(stillSwallowed)
			.filter(([file, count]) => (now[file] ?? 0) < count)
			.map(([file, count]) => `${file}: listed ${count}, now ${now[file] ?? 0}`);
		expect(stale).toEqual([]);
	});
});

// Notification decisions are the server's (root AGENTS.md): its router decides what is raised, on
// which channel and in what words, and tells the PC's agent, the webhook and open pages. A page
// renders what it is sent. So nothing in the client relays a notification or a wrist feed to the
// agent, reads the filters the browser used to keep (but for the one-time import), or raises a
// browser notification anywhere but where the server's are carried out.
const decidesNotifications: { what: string; pattern: RegExp; allowed: string[] }[] = [
	{ what: 'relays to the agent', pattern: /agent\/(?:notify|wrist-feed)\b/, allowed: [] },
	{ what: 'reads the stored filters', pattern: /sharedFeedFilters/, allowed: ['lib/notifications/noty.ts'] },
	{ what: 'raises a browser notification', pattern: /new Notification\(/, allowed: ['lib/notifications/noty.svelte.ts'] },
	{ what: 'handles the server\'s notification', pattern: /['"]browserNotification['"]/, allowed: ['lib/notifications/noty.svelte.ts'] }
];

function notificationDecisions(files: { name: string; source: string }[]): string[] {
	return files.flatMap(({ name, source }) =>
		decidesNotifications.filter((rule) => !rule.allowed.includes(name) && rule.pattern.test(source)).map((rule) => `${name}: ${rule.what}`)
	);
}

describe('notification decisions ratchet', () => {
	test('the scan sees a relay, a filter read and a notification raised outside their one place', () => {
		const planted = [
			{ name: 'lib/components/x.svelte', source: "await api.post(ownPath('/agent/notify'), body);\nnew Notification('Ann');" },
			{ name: 'lib/notifications/noty.ts', source: "read('sharedFeedFilters', null)" },
			{ name: 'routes/y/+page.svelte', source: "readSetting('sharedFeedFilters', null)" }
		];
		expect(notificationDecisions(planted)).toEqual([
			'lib/components/x.svelte: relays to the agent',
			'lib/components/x.svelte: raises a browser notification',
			'routes/y/+page.svelte: reads the stored filters'
		]);
	});

	test('nothing in the client decides or relays a notification', () => {
		const files = sourceFiles(src).map((file) => ({ name: relative(src, file).replaceAll('\\', '/'), source: readFileSync(file, 'utf8') }));
		expect(notificationDecisions(files)).toEqual([]);
	});
});

// The account's settings are read and written whole, so two writers with their own copies revert
// each other's fields. Only the module that holds the one copy requests them.
const settingsRequest = /\b(?:ownPath|accountPath|path)\(\s*(?:\w+,\s*)?['"`]\/settings(?=['"`/?])/;
const settingsOwner = 'lib/settings/account-settings.svelte.ts';

function settingsRequesters(files: { name: string; source: string }[]): string[] {
	return files.filter(({ name, source }) => name !== settingsOwner && settingsRequest.test(source)).map(({ name }) => name);
}

describe('account settings ratchet', () => {
	test('the scan sees a settings request outside the module and leaves a page link alone', () => {
		const planted = [
			{ name: 'lib/components/x.svelte', source: "settings = await api.get(ownPath('/settings'));" },
			{ name: 'lib/components/y.svelte', source: "await api.put(path('/settings'), next);" },
			{ name: 'lib/components/z.svelte', source: "goto('/settings'); page.url.pathname === '/settings'" },
			{ name: settingsOwner, source: "api.get(ownPath('/settings'))" }
		];
		expect(settingsRequesters(planted)).toEqual(['lib/components/x.svelte', 'lib/components/y.svelte']);
	});

	test('only the account settings module requests them', () => {
		const files = sourceFiles(src).map((file) => ({ name: relative(src, file).replaceAll('\\', '/'), source: readFileSync(file, 'utf8') }));
		expect(settingsRequesters(files)).toEqual([]);
	});
});


// A third and a fourth ratchet count, per file, what the direction of the client says should go
// down. REST calls belong in the plain modules under lib (the details dialogs' modules, the
// stores), not in components; and wording belongs in paraglide messages, not in English literals
// handed to a toast or to the details dialogs' `actions.act` / `actions.confirm`. Counts may only
// fall, no file joins either list, and a count higher than what the file still does fails too,
// so each extraction lowers its own. Text in markup is not scanned: too many false positives.

const restCalls = /\bapi\.(?:get|post|put|patch|delete)\b/g;

function restCallCount(source: string): number {
	return [...source.matchAll(restCalls)].length;
}

/** The arguments of the call whose `(` is at `open`, split at top-level commas, strings and brackets respected. */
function callArguments(source: string, open: number): string[] {
	const args: string[] = [];
	let depth = 0;
	let start = open + 1;
	for (let i = open; i < source.length; i++) {
		const c = source[i];
		if (c === '"' || c === "'" || c === '`') {
			// Skip the literal; a template's `${}` is not parsed, which is good enough for a message.
			for (i++; i < source.length && source[i] !== c; i++) if (source[i] === '\\') i++;
		} else if (c === '(' || c === '[' || c === '{') {
			depth++;
		} else if (c === ')' || c === ']' || c === '}') {
			depth--;
			if (depth === 0) {
				args.push(source.slice(start, i).trim());
				return args;
			}
		} else if (c === ',' && depth === 1) {
			args.push(source.slice(start, i).trim());
			start = i + 1;
		}
	}
	return args;
}

const englishLiteral = /^(['"`])[A-Z]/;

/** Literal English messages given to `toast.*(...)` and as the message of `actions.act(...)` / `actions.confirm(...)`. */
function englishMessages(source: string): number {
	let count = 0;
	for (const match of source.matchAll(/\btoast\.\w+\(|\bactions\.(act|confirm)\(/g)) {
		const args = callArguments(source, match.index + match[0].length - 1);
		// act(run, done), confirm(command, run, done); a toast's message is its first argument.
		const message = match[1] === 'act' ? args[1] : match[1] === 'confirm' ? args[2] : args[0];
		if (message && englishLiteral.test(message)) count++;
	}
	return count;
}

function countsByFile(count: (source: string) => number, files: string[]): Record<string, number> {
	const found: Record<string, number> = {};
	for (const file of files) {
		const n = count(readFileSync(file, 'utf8'));
		if (n > 0) found[relative(src, file).replaceAll('\\', '/')] = n;
	}
	return found;
}

function ratchetFailures(now: Record<string, number>, listed: Record<string, number>): { more: string[]; stale: string[] } {
	return {
		more: Object.entries(now).filter(([file, n]) => n > (listed[file] ?? 0)).map(([file, n]) => `${file}: ${n}, listed ${listed[file] ?? 0}`),
		stale: Object.entries(listed).filter(([file, n]) => (now[file] ?? 0) < n).map(([file, n]) => `${file}: listed ${n}, now ${now[file] ?? 0}`)
	};
}

/** REST calls per component and page as they were when the rule came. Lower a count when you move calls into a module; never raise one or add a file. */
const stillRequesting: Record<string, number> = {
	'lib/components/activity/game-log-sessions.svelte': 1,
	'lib/components/common/emoji.svelte': 1,
	'lib/components/common/user-context-menu.svelte': 1,
	'lib/components/details/avatar-gallery.svelte': 3,
	'lib/components/details/memo-card.svelte': 2,
	'lib/components/details/set-avatar-styles-dialog.svelte': 2,
	'lib/components/details/set-world-tags-dialog.svelte': 1,
	'lib/components/details/user-activity-tab.svelte': 2,
	'lib/components/details/world-allowed-domains-dialog.svelte': 1,
	'lib/components/details/world-rating.svelte': 3,
	'lib/components/details/world-store-tab.svelte': 1,
	'lib/components/dialogs/edit-profile-dialog.svelte': 9,
	'lib/components/dialogs/gallery-select-dialog.svelte': 2,
	'lib/components/dialogs/moderate-group-dialog.svelte': 1,
	'lib/components/dialogs/moderation-report-dialog.svelte': 1,
	'lib/components/dialogs/store-check-dialogs.svelte': 5,
	'lib/components/favorites/favorite-button.svelte': 6,
	'lib/components/favorites/favorites-transfer.svelte': 5,
	'lib/components/favorites/favorites-view.svelte': 23,
	'lib/components/group-moderation/ban-import-dialog.svelte': 1,
	'lib/components/group/group-edit-dialog.svelte': 3,
	'lib/components/group/group-event-edit-dialog.svelte': 3,
	'lib/components/group/group-members-tab.svelte': 1,
	'lib/components/group/group-photos-tab.svelte': 6,
	'lib/components/group/group-post-edit-dialog.svelte': 2,
	'lib/components/group/group-roles.svelte': 12,
	'lib/components/group/group-store-tab.svelte': 1,
	'lib/components/group/group-transfer-dialog.svelte': 3,
	'lib/components/instance/instance-announcement-dialog.svelte': 1,
	'lib/components/instance/instance-calendar-link-dialog.svelte': 2,
	'lib/components/instance/instance-info.svelte': 4,
	'lib/components/instance/instance-queue-toasts.svelte': 1,
	'lib/components/instance/launch-dialog.svelte': 1,
	'lib/components/instance/new-instance-dialog.svelte': 2,
	'lib/components/instance/previous-instance-info.svelte': 1,
	'lib/components/instance/previous-instances-dialog.svelte': 1,
	'lib/components/invite/boop-dialog.svelte': 1,
	'lib/components/invite/invite-dialog.svelte': 4,
	'lib/components/invite/invite-group-dialog.svelte': 1,
	'lib/components/invite/invite-message-dialog.svelte': 2,
	'lib/components/invite/invite-response-dialog.svelte': 1,
	'lib/components/layout/app-sidebar.svelte': 1,
	'lib/components/layout/server-token-gate.svelte': 1,
	'lib/components/layout/vrchat-login-gate.svelte': 11,
	'lib/components/settings/advanced-tab.svelte': 2,
	'lib/components/settings/database-cleanup.svelte': 1,
	'lib/components/settings/session-webhook.svelte': 3,
	'lib/components/settings/system-tab.svelte': 3,
	'lib/components/tools/auto-change-status-dialog.svelte': 2,
	'lib/components/tools/calendar-dialog.svelte': 3,
	'lib/components/tools/calendar-event-details.svelte': 1,
	'lib/components/tools/export-dialogs.svelte': 3,
	'lib/components/tools/group-lists-dialog.svelte': 6,
	'lib/components/tools/info-push-dialog.svelte': 1,
	'lib/components/tools/invite-messages-dialog.svelte': 2,
	'lib/components/tools/moderation-reports-dialog.svelte': 1,
	'lib/components/tools/note-export-dialog.svelte': 2,
	'lib/components/tools/purchase-history-dialog.svelte': 2,
	'lib/components/tools/set-avatar-tags-dialog.svelte': 2,
	'lib/components/tools/status-rules-editor.svelte': 8,
	'routes/charts-hot-worlds/+page.svelte': 2,
	'routes/charts-instance/+page.svelte': 2,
	'routes/charts-mutual/+page.svelte': 5,
	'routes/game-log/+page.svelte': 1,
	'routes/launch/+page.svelte': 2,
	'routes/moderation/+page.svelte': 3,
	'routes/my-avatars/+page.svelte': 8,
	'routes/player-list/+page.svelte': 1,
	'routes/search/+page.svelte': 6,
	'routes/tools/gallery/+page.svelte': 15,
	'routes/tools/screenshot-metadata/+page.svelte': 1,
	'routes/tools/vrchat-store/+page.svelte': 2
};

/** Literal English messages per file as they were when the rule came. Replace one with a paraglide message and lower the count; never raise one or add a file. */
const stillEnglish: Record<string, number> = {
	'lib/components/details/set-world-tags-dialog.svelte': 1,
	'lib/components/details/world-allowed-domains-dialog.svelte': 1,
	'lib/components/dialogs/image-viewer-host.svelte': 2,
	'lib/components/dialogs/store-check-dialogs.svelte': 1,
	'lib/components/group/group-post-edit-dialog.svelte': 1,
	'lib/components/instance/instance-queue-toasts.svelte': 2,
	'lib/components/instance/new-instance-dialog.svelte': 1,
	'lib/components/invite/invite-group-dialog.svelte': 1,
	'lib/components/layout/vrchat-login-gate.svelte': 1,
	'lib/components/settings/interface-tab.svelte': 1,
	'lib/components/tools/launch-options-dialog.svelte': 1,
	'lib/groups/group-moderation.svelte.ts': 1,
	'lib/helpers/download.ts': 1,
	'lib/settings/account-settings.svelte.ts': 3,
	'lib/settings/appearance.svelte.ts': 1,
	'lib/settings/translation.svelte.ts': 4,
	'routes/launch/+page.svelte': 1,
	'routes/search/+page.svelte': 1,
	'routes/tools/screenshot-metadata/+page.svelte': 5
};

describe('REST calls in components ratchet', () => {
	test('the scan counts each REST call and leaves a module or a comment about one alone', () => {
		expect(restCallCount("const a = await api.get<Friend[]>(path);\nawait api.post(path, {});\napi.delete(path)")).toBe(3);
		expect(restCallCount("await actions.act(() => api.put(base, { name }), 'x');")).toBe(1);
		expect(restCallCount('const apiary = 1; mapi.get(1); fetchApi.get(x);')).toBe(0);
	});

	test('no component or page makes a REST call it did not make before', () => {
		const files = [...svelteFiles(join(src, 'lib/components')), ...svelteFiles(join(src, 'routes'))];
		expect(ratchetFailures(countsByFile(restCallCount, files), stillRequesting).more).toEqual([]);
	});

	test('the list counts only what is still requested', () => {
		const files = [...svelteFiles(join(src, 'lib/components')), ...svelteFiles(join(src, 'routes'))];
		expect(ratchetFailures(countsByFile(restCallCount, files), stillRequesting).stale).toEqual([]);
	});
});

describe('literal English message ratchet', () => {
	test('the scan sees a literal toast and action message and leaves messages and other arguments alone', () => {
		expect(englishMessages("toast.success('Saved');")).toBe(1);
		expect(englishMessages('toast.error("Could not save");')).toBe(1);
		expect(englishMessages("actions.act(() => api.put(base, { name }), 'Avatar renamed');")).toBe(1);
		expect(englishMessages("actions.confirm(m.x(), async () => {\n\tawait api.delete(a, { reason: 'Because' });\n}, 'Deleted', false);")).toBe(1);
		expect(englishMessages('toast.success(m.message_saved());')).toBe(0);
		expect(englishMessages("toast.success(`${count} saved`);")).toBe(0);
		expect(englishMessages("actions.confirm('Not a message', () => api.post(a), m.done());")).toBe(0);
		expect(englishMessages("actions.act(() => api.put(base, { name: 'Alice' }));")).toBe(0);
		expect(englishMessages("toast.dismiss(); logger.toast('Hi');")).toBe(0);
	});

	test('no file hands a toast or an action a literal English message it did not before', () => {
		expect(ratchetFailures(countsByFile(englishMessages, sourceFiles(src)), stillEnglish).more).toEqual([]);
	});

	test('the list counts only what is still literal', () => {
		expect(ratchetFailures(countsByFile(englishMessages, sourceFiles(src)), stillEnglish).stale).toEqual([]);
	});
});
