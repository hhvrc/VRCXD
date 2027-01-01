import { readFileSync } from 'node:fs';
import { beforeEach, describe, expect, test, vi } from 'vitest';

// The real REST client against a fake server that keeps credentials as the server's contract says.
const stored = vi.hoisted(() => ({ writes: [] as string[] }));
vi.stubGlobal('localStorage', { getItem: () => null, setItem: (...args: string[]) => void stored.writes.push(args.join('=')), removeItem: () => {} });
vi.stubGlobal('sessionStorage', { getItem: () => null, setItem: (...args: string[]) => void stored.writes.push(args.join('=')), removeItem: () => {} });

const { MCP_DEFAULT_EXPIRY_DAYS, MCP_EXPIRY_DAYS, McpCredentials, mcpEndpoint, mcpTokenExpired, sendsInTheClear } = await import('../settings/mcp-credentials.svelte.js');
type McpToken = import('../settings/mcp-credentials.svelte.js').McpToken;

const OWNER = 'usr_mcp_owner';
const BASE = `/1/accounts/${OWNER}/mcp-tokens`;
const row = (id: string, name: string): McpToken => ({ id, name, createdAt: '2026-12-01T00:00:00Z', expiresAt: '2027-03-01T00:00:00Z' });

let server: McpToken[];
let calls: { method: string; url: string; body: unknown }[];
let fail: ((method: string) => Response | undefined) | undefined;
let secrets: number;
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status });

vi.stubGlobal('fetch', async (url: string, init: RequestInit) => {
	const method = init.method!;
	const body = init.body ? JSON.parse(init.body as string) : undefined;
	calls.push({ method, url, body });
	const failure = fail?.(method);
	if (failure) return failure;
	if (url === BASE && method === 'GET') return json({ enabled: true, tokens: server });
	if (url === BASE && method === 'POST') {
		const token = row(`id-${secrets + 1}`, body.name);
		server = [token, ...server];
		return json({ token, secret: `vrcxd_mcp_secret${++secrets}` });
	}
	const [, id, action] = /\/mcp-tokens\/([^/]+)(\/rotate)?$/.exec(url)!;
	const token = server.find((t) => t.id === id);
	if (!token) return json({ type: 'McpToken.NotFound', title: 'No such credential.', status: 404 }, 404);
	if (action) return json({ token, secret: `vrcxd_mcp_secret${++secrets}` });
	server = server.filter((t) => t !== token);
	return new Response(null, { status: 204 });
});

beforeEach(() => {
	server = [row('a', 'Hermes'), row('b', 'Paired voice')];
	calls = [];
	fail = undefined;
	secrets = 0;
	stored.writes.length = 0;
});

describe('MCP credentials', () => {
	test('a new credential shows its secret until it is dismissed, and stores it nowhere', async () => {
		const credentials = new McpCredentials(OWNER);
		await credentials.load();
		expect(await credentials.create('  Laptop ', 30)).toBe(true);
		expect(calls.at(-1)).toEqual({ method: 'POST', url: BASE, body: { name: 'Laptop', expiresInDays: 30 } });
		expect(credentials.issued?.secret).toBe('vrcxd_mcp_secret1');
		expect(credentials.tokens.map((t) => t.name)).toEqual(['Laptop', 'Hermes', 'Paired voice']);
		expect(JSON.stringify(credentials.tokens)).not.toContain('vrcxd_mcp_');
		credentials.dismiss();
		expect(credentials.issued).toBeUndefined();
		expect(stored.writes).toEqual([]);
	});

	test('rotating keeps the credential and revoking takes off that one only', async () => {
		const credentials = new McpCredentials(OWNER);
		await credentials.load();
		expect(await credentials.rotate(credentials.tokens[0], 90)).toBe(true);
		expect(calls.at(-1)).toEqual({ method: 'POST', url: `${BASE}/a/rotate`, body: { expiresInDays: 90 } });
		expect(credentials.issued?.token.id).toBe('a');
		expect(credentials.tokens.map((t) => t.id)).toEqual(['a', 'b']);
		expect(await credentials.revoke(credentials.tokens[0])).toBe(true);
		expect(calls.at(-1)).toMatchObject({ method: 'DELETE', url: `${BASE}/a` });
		expect(credentials.tokens.map((t) => t.id)).toEqual(['b']);
	});

	test('a secret that arrives after the page or account is left is not kept', async () => {
		const credentials = new McpCredentials(OWNER);
		const creating = credentials.create('Hermes', 90);
		credentials.close();
		await creating;
		expect(credentials.issued).toBeUndefined();
	});

	test('one change runs at a time, so a double click makes one credential', async () => {
		const credentials = new McpCredentials(OWNER);
		const first = credentials.create('Hermes', 90);
		expect(await credentials.create('Hermes', 90)).toBe(false);
		expect(await first).toBe(true);
		expect(calls).toHaveLength(1);
	});

	test('a refused change says why and reads the list again', async () => {
		const credentials = new McpCredentials(OWNER);
		await credentials.load();
		server = [row('b', 'Paired voice')];
		expect(await credentials.rotate(credentials.tokens[0], 90)).toBe(false);
		expect(credentials.error).toBe('No such credential.');
		expect(credentials.issued).toBeUndefined();
		expect(credentials.tokens.map((t) => t.id)).toEqual(['b']);

		fail = (method) => (method === 'POST' ? json({ type: 'McpToken.LimitReached', title: 'Limit reached.', status: 409 }, 409) : undefined);
		expect(await credentials.create('One more', 90)).toBe(false);
		expect(credentials.error).toBe('Limit reached.');
		expect(credentials.busy).toBe(false);
	});

	test('a list that cannot be read is not taken for an empty one', async () => {
		fail = () => json({ type: 'Account.NotFound', title: 'Unknown account.', status: 404 }, 404);
		const credentials = new McpCredentials(OWNER);
		expect(await credentials.load()).toBe(false);
		expect(credentials.loaded).toBe(false);
		expect(credentials.error).toBe('Unknown account.');
	});
});

test('the endpoint is on the page\'s own origin and holds no credential', () => {
	expect(mcpEndpoint('https://vrcx.example')).toBe('https://vrcx.example/1/mcp');
	expect(sendsInTheClear('https://vrcx.example')).toBe(false);
	expect(sendsInTheClear('http://localhost:4299')).toBe(false);
	expect(sendsInTheClear('http://127.0.0.1:4299')).toBe(false);
	expect(sendsInTheClear('http://[::1]:4299')).toBe(false);
	expect(sendsInTheClear('http://127.0.0.1.example')).toBe(true);
	expect(sendsInTheClear('http://192.168.1.5')).toBe(true);
});

test('a credential is expired from the moment it says', () => {
	const at = Date.parse('2027-03-01T00:00:00Z');
	expect(mcpTokenExpired(row('a', 'Hermes'), at - 1)).toBe(false);
	expect(mcpTokenExpired(row('a', 'Hermes'), at)).toBe(true);
});

test('every lifetime offered is one the server takes', () => {
	const { limits } = JSON.parse(readFileSync(new URL('../../../../server/Common/Protos/vrchat-limits.json', import.meta.url), 'utf8')) as { limits: { name: string; min: number; max: number }[] };
	const lifetime = limits.find((l) => l.name === 'MCP token lifetime in days')!;
	expect(MCP_EXPIRY_DAYS).toContain(MCP_DEFAULT_EXPIRY_DAYS);
	expect(MCP_EXPIRY_DAYS.filter((days) => days < lifetime.min || days > lifetime.max)).toEqual([]);
});
