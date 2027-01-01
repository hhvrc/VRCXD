import { accountPath, api, ApiError } from '#lib/api/client.js';

// The account's credentials for the MCP endpoint: one per assistant, so Hermes and the paired voice
// assistant can each be cut off without the other. They open /1/mcp and nothing else, unlike the
// server's own API token, which should not be handed to either.

export type McpToken = { id: string; name: string; createdAt: string; expiresAt: string };
type McpTokenList = { enabled: boolean; tokens: McpToken[] };
export type IssuedMcpToken = { token: McpToken; secret: string };

export const MCP_TOKEN_NAME_MAX = 64;
export const MCP_EXPIRY_DAYS = [7, 30, 90, 180, 365] as const;
export const MCP_DEFAULT_EXPIRY_DAYS = 90;

/** The endpoint's address beside this page, which the web container forwards to the server. */
export const mcpEndpoint = (origin: string): string => new URL('/1/mcp', origin).href;

/** Whether a credential sent to this origin could be read on the way: plain http to another machine. */
export function sendsInTheClear(origin: string): boolean {
	const { protocol, hostname } = new URL(origin);
	return protocol !== 'https:' && !/^(localhost|127(\.\d+){3}|\[::1\])$/.test(hostname);
}

export const mcpTokenExpired = (token: McpToken, now = Date.now()): boolean => Date.parse(token.expiresAt) <= now;

/**
 * One account's credentials as the settings page shows them. A new secret is held in `issued` only,
 * in memory, until it is dismissed: the server cannot show it again, and nothing here may store it.
 */
export class McpCredentials {
	enabled = $state(true);
	tokens = $state<McpToken[]>([]);
	loaded = $state(false);
	busy = $state(false);
	error = $state('');
	issued = $state<IssuedMcpToken>();
	#closed = false;
	readonly #base: string;

	constructor(owner: string) {
		this.#base = accountPath(owner, '/mcp-tokens');
	}

	load(): Promise<boolean> {
		return this.#run(() => this.#read());
	}

	create(name: string, expiresInDays: number): Promise<boolean> {
		return this.#run(async () => {
			const issued = await api.post<IssuedMcpToken>(this.#base, { name: name.trim(), expiresInDays });
			this.#show(issued, [issued.token, ...this.tokens]);
		}, true);
	}

	/** A new secret for the same credential; the server refuses the old one at once. */
	rotate(token: McpToken, expiresInDays: number): Promise<boolean> {
		return this.#run(async () => {
			const issued = await api.post<IssuedMcpToken>(`${this.#path(token)}/rotate`, { expiresInDays });
			this.#show(issued, this.tokens.map((t) => (t.id === issued.token.id ? issued.token : t)));
		}, true);
	}

	revoke(token: McpToken): Promise<boolean> {
		return this.#run(async () => {
			await api.delete(this.#path(token));
			this.tokens = this.tokens.filter((t) => t.id !== token.id);
		}, true);
	}

	dismiss(): void {
		this.issued = undefined;
	}

	/** The page or the account is gone: the secret is forgotten, and one still on its way is not kept. */
	close(): void {
		this.#closed = true;
		this.dismiss();
	}

	#path(token: McpToken): string {
		return `${this.#base}/${encodeURIComponent(token.id)}`;
	}

	#show(issued: IssuedMcpToken, tokens: McpToken[]): void {
		if (this.#closed) return;
		this.issued = issued;
		this.tokens = tokens;
	}

	async #read(): Promise<void> {
		const list = await api.get<McpTokenList>(this.#base);
		this.enabled = list.enabled;
		this.tokens = list.tokens;
		this.loaded = true;
	}

	/** Runs one request at a time and tells whether it worked; `error` says why when it did not. */
	async #run(work: () => Promise<void>, changes = false): Promise<boolean> {
		if (this.busy) return false;
		this.busy = true;
		this.error = '';
		try {
			await work();
			return true;
		} catch (err) {
			let message = ApiError.from(err).message;
			// A change whose answer was lost may still have been made, and a credential may have been
			// revoked in another tab, so the list is read again rather than left as it was.
			if (changes) {
				try {
					await this.#read();
				} catch (again) {
					const more = ApiError.from(again).message;
					if (more !== message) message += ` ${more}`;
				}
			}
			this.error = message;
			return false;
		} finally {
			this.busy = false;
		}
	}
}
