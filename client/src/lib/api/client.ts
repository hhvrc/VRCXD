// REST access to the server, which also serves this UI - calls go to the page's own origin
// (proxied to the server by `vite dev`, see vite.config.ts). Every /1/... route takes the
// server's API token; errors come back as RFC 9457 problem details with a stable `type`.
//
// Pages are prerendered, so only call api() at runtime in the browser (onMount, event
// handlers, $effect), never at module top level.

import { recentActions } from './recent-actions.svelte';
import { slowRequests } from './slow-requests.svelte';
import { serverAuth } from './server-auth.svelte';
import { readText, storeText } from '../settings/settings-storage';

const TOKEN_KEY = 'vrcx.serverToken';

// The server's single shared API token (VRCX:Auth:Token), entered once by the user and
// remembered per browser.
export const getServerToken = (): string => readText(TOKEN_KEY);
export const setServerToken = (token: string): void => storeText(TOKEN_KEY, token);

let cookieFor: { token: string; ready: Promise<void>; done: boolean } | undefined;

/**
 * The cookie the server lets the live socket and /1/images in by (the server's MediaCookie). A
 * browser cannot set a header on either, and the token in their URLs ended up in proxy logs. Any
 * request with the token sets the cookie; the socket asks for it once per token before it connects.
 */
export const mediaCookie = {
	/** Set for the current token: the socket can connect without waiting. */
	isReady(): boolean {
		return cookieFor?.token === getServerToken() && cookieFor.done;
	},
	ensure(): Promise<void> {
		const token = getServerToken();
		if (cookieFor?.token !== token) {
			const entry: NonNullable<typeof cookieFor> = { token, done: false, ready: Promise.resolve() };
			// A failure is the socket's to report: it is refused, and asks again.
			entry.ready = fetch('/1/auth/media-cookie', { method: 'POST', headers: { VrcxToken: token } })
				.then(() => undefined, () => undefined)
				.then(() => void (entry.done = true));
			cookieFor = entry;
		}
		return cookieFor.ready;
	},
	/** Asks again next time: the socket was refused, so the cookie it relied on may be gone. */
	forget(): void {
		cookieFor = undefined;
	},
	/** Takes the cookie off on the server, before the token is forgotten here. */
	async clear(): Promise<void> {
		cookieFor = undefined;
		await fetch('/1/auth/media-cookie', { method: 'DELETE', headers: { VrcxToken: getServerToken() } }).catch(() => undefined);
	}
};

export type Problem = {
	type: string;
	title: string;
	status: number;
	detail?: string;
	errors?: Record<string, string[]>;
};

export class ApiError extends Error {
	constructor(
		public readonly status: number,
		public readonly problem: Problem | undefined,
		message: string
	) {
		super(message);
	}

	/** The problem's stable type ("User.NotFound"), or "" for a non-problem failure. */
	get type(): string {
		return this.problem?.type ?? '';
	}

	static from(err: unknown): ApiError {
		if (err instanceof ApiError) return err;
		return new ApiError(0, undefined, err instanceof Error ? err.message : String(err));
	}
}

export type PagedResult<T> = {
	items: T[];
	page: number;
	pageSize: number;
	totalCount: number;
	totalPages: number;
};

type Query = Record<string, string | number | boolean | undefined | null>;

function withQuery(path: string, query?: Query): string {
	if (!query) return path;
	const params = new URLSearchParams();
	for (const [key, value] of Object.entries(query)) {
		if (value === undefined || value === null || value === '') continue;
		params.set(key, String(value));
	}
	const qs = params.toString();
	return qs ? `${path}?${qs}` : path;
}

/** A response read to the end, so one answer can be handed to every caller that waited for it. */
type ReadResponse = { status: number; statusText: string; body: string };

// Identical GETs under way are sent once and their answer handed to every caller, keyed by the
// URL and the token it goes with (the account is in the URL). Nothing is kept after the answer:
// the next GET goes to the server again. A write or a live event drops the ones under way from
// sharing, so a read asked for after a change never gets an answer from before it.
const sharedGets = new Map<string, Promise<ReadResponse>>();

/** Later GETs no longer join the ones under way; those still answer whoever asked for them. */
export function stopSharingGets(): void {
	sharedGets.clear();
}

async function send(method: string, path: string, url: string, headers: Record<string, string>, body: unknown): Promise<ReadResponse> {
	const started = performance.now();
	let response: Response;
	try {
		response = await fetch(url, {
			method,
			headers,
			body: body === undefined ? undefined : JSON.stringify(body)
		});
	} catch (err) {
		throw new ApiError(0, undefined, `Couldn't reach the server: ${(err as Error).message}`);
	}
	if (response.status === 401) serverAuth.needsToken = true;
	try {
		return { status: response.status, statusText: response.statusText, body: await response.text() };
	} finally {
		// Timed until the body is read, as the page waits for it; the server says where its part went.
		slowRequests.note(method, path, response.status, performance.now() - started, response.headers.get('server-timing'));
	}
}

async function request<T>(method: string, path: string, body?: unknown, query?: Query): Promise<T> {
	const headers: Record<string, string> = { accept: 'application/json' };
	const token = getServerToken();
	if (token) headers['VrcxToken'] = token;
	if (body !== undefined) headers['content-type'] = 'application/json';
	const url = withQuery(path, query);

	let read: Promise<ReadResponse>;
	if (method === 'GET') {
		const key = `${token}\n${url}`;
		let shared = sharedGets.get(key);
		if (!shared) {
			shared = send(method, path, url, headers, body);
			sharedGets.set(key, shared);
			const settled = () => {
				if (sharedGets.get(key) === shared) sharedGets.delete(key);
			};
			shared.then(settled, settled);
		}
		read = shared;
	} else {
		stopSharingGets();
		read = send(method, path, url, headers, body).finally(stopSharingGets);
	}
	return readResponse<T>(method, path, body, await read);
}

function readResponse<T>(method: string, path: string, body: unknown, response: ReadResponse): T {
	if (response.status < 200 || response.status > 299) {
		let problem: Problem | undefined;
		try {
			problem = JSON.parse(response.body) as Problem;
		} catch {
			// Not a problem body.
		}
		const validation = problem?.errors ? Object.values(problem.errors).flat().join(' ') : '';
		const message = problem?.detail || validation || problem?.title || `${response.status} ${response.statusText}`;
		throw new ApiError(response.status, problem, message);
	}
	recentActions.noteRequest(method, path, body);
	if (response.status === 204) return undefined as T;
	// Each caller parses its own copy, so one changing what it got changes nothing for another.
	return JSON.parse(response.body) as T;
}

/** Sends a multipart form, for the uploads JSON can't carry. */
async function upload<T>(path: string, form: FormData): Promise<T> {
	const headers: Record<string, string> = { accept: 'application/json' };
	const token = getServerToken();
	if (token) headers['VrcxToken'] = token;
	stopSharingGets();
	const response = await fetch(path, { method: 'POST', headers, body: form }).finally(stopSharingGets);
	if (response.status === 401) serverAuth.needsToken = true;
	if (!response.ok) {
		const problem = (await response.json().catch(() => undefined)) as Problem | undefined;
		throw new ApiError(response.status, problem, problem?.detail || problem?.title || `${response.status} ${response.statusText}`);
	}
	recentActions.noteRequest('POST', path);
	if (response.status === 204) return undefined as T;
	return (await response.json()) as T;
}


/** Sends raw bytes as the body, for a file going up in parts (the legacy import). */
async function putBytes<T>(path: string, body: Blob, query?: Query): Promise<T> {
	const headers: Record<string, string> = { accept: 'application/json', 'content-type': 'application/octet-stream' };
	const token = getServerToken();
	if (token) headers['VrcxToken'] = token;
	let response: Response;
	try {
		stopSharingGets();
		response = await fetch(withQuery(path, query), { method: 'PUT', headers, body }).finally(stopSharingGets);
	} catch (err) {
		throw new ApiError(0, undefined, `Couldn't reach the server: ${(err as Error).message}`);
	}
	if (response.status === 401) serverAuth.needsToken = true;
	if (!response.ok) {
		const problem = (await response.json().catch(() => undefined)) as Problem | undefined;
		throw new ApiError(response.status, problem, problem?.detail || problem?.title || `${response.status} ${response.statusText}`);
	}
	return (await response.json()) as T;
}

export const api = {
	upload,
	putBytes,
	get: <T>(path: string, query?: Query) => request<T>('GET', path, undefined, query),
	post: <T>(path: string, body?: unknown, query?: Query) => request<T>('POST', path, body ?? null, query),
	put: <T>(path: string, body?: unknown) => request<T>('PUT', path, body),
	patch: <T>(path: string, body?: unknown) => request<T>('PATCH', path, body),
	delete: <T = void>(path: string, query?: Query) => request<T>('DELETE', path, undefined, query)
};

export function accountPath(ownerUserId: string, rest = ''): string {
	return `/1/accounts/${encodeURIComponent(ownerUserId)}${rest}`;
}
