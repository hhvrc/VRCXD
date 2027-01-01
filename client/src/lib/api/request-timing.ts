// Where a request to the server spent its time. The server answers every API request with a
// Server-Timing header (RequestTimingMiddleware: pace, lock, vrchat, db, redis, total); the client
// times the whole round trip and keeps the slow ones so Settings > Advanced > Diagnostics can show
// them. There is no counterpart in the original, which talked to VRChat itself.

/** One metric of a Server-Timing header: `vrchat;dur=312.4;desc="2 calls"`. */
export type TimingMetric = { name: string; dur?: number; desc?: string };

/**
 * Reads a Server-Timing header (https://w3c.github.io/server-timing/): metrics separated by commas,
 * parameters by semicolons, a description that may be a quoted string holding either. A metric
 * that cannot be read is left out, never the whole header.
 */
export function parseServerTiming(header: string | null | undefined): TimingMetric[] {
	if (!header) return [];
	const metrics: TimingMetric[] = [];
	for (const entry of splitOutsideQuotes(header, ',')) {
		const [first, ...params] = splitOutsideQuotes(entry, ';');
		const name = first.trim();
		if (!/^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$/.test(name)) continue;
		const metric: TimingMetric = { name };
		for (const param of params) {
			const eq = param.indexOf('=');
			if (eq < 0) continue;
			const key = param.slice(0, eq).trim().toLowerCase();
			const value = unquote(param.slice(eq + 1).trim());
			if (key === 'dur' && metric.dur === undefined) {
				const dur = Number(value);
				if (Number.isFinite(dur)) metric.dur = dur;
			} else if (key === 'desc' && metric.desc === undefined) {
				metric.desc = value;
			}
		}
		metrics.push(metric);
	}
	return metrics;
}

function splitOutsideQuotes(text: string, separator: string): string[] {
	const parts: string[] = [];
	let current = '';
	let quoted = false;
	for (let i = 0; i < text.length; i++) {
		const c = text[i];
		if (quoted && c === '\\' && i + 1 < text.length) {
			current += c + text[++i];
			continue;
		}
		if (c === '"') quoted = !quoted;
		if (c === separator && !quoted) {
			parts.push(current);
			current = '';
		} else {
			current += c;
		}
	}
	parts.push(current);
	return parts.filter((p) => p.trim() !== '');
}

function unquote(value: string): string {
	if (value.length < 2 || !value.startsWith('"') || !value.endsWith('"')) return value;
	return value.slice(1, -1).replace(/\\(.)/g, '$1');
}

/** The newest `capacity` items, newest first. */
export class RingBuffer<T> {
	#items: T[] = [];
	constructor(readonly capacity: number) {}

	push(item: T): void {
		this.#items = [item, ...this.#items].slice(0, this.capacity);
	}

	get items(): readonly T[] {
		return this.#items;
	}

	clear(): void {
		this.#items = [];
	}
}

/** As the server's slow-request log (VRCX:Profiling:SlowRequestMs, 1000 by default). */
export const SLOW_REQUEST_MS = 1000;

export type SlowRequest = {
	at: number;
	method: string;
	path: string;
	status: number;
	/** The whole round trip as the browser saw it. */
	ms: number;
	/** What the server said, empty when it sent no Server-Timing. */
	server: TimingMetric[];
};

/** The slow request to keep, or null for one under the threshold. */
export function slowRequest(method: string, path: string, status: number, ms: number, header: string | null, at = Date.now(), threshold = SLOW_REQUEST_MS): SlowRequest | null {
	if (ms < threshold) return null;
	return { at, method, path, status, ms: Math.round(ms), server: parseServerTiming(header) };
}

/**
 * "vrchat 812 ms (3 calls) · db 4 ms (12 queries) · server 20 ms · network 230 ms": the phases that
 * took time, then the server's own time outside them (its code, or a VRChat answer shared with
 * another request), then what its total does not explain (the network, and the browser reading the
 * answer). Phases at zero are left out so the one that matters stands out.
 */
export function describeSlowRequest(entry: SlowRequest): string {
	const parts: string[] = [];
	let serverTotal: number | undefined;
	for (const metric of entry.server) {
		if (metric.name === 'total') {
			serverTotal = metric.dur;
			continue;
		}
		const dur = Math.round(metric.dur ?? 0);
		if (dur <= 0) continue;
		parts.push(`${metric.name} ${dur} ms${metric.desc ? ` (${metric.desc})` : ''}`);
	}
	if (serverTotal !== undefined) {
		const rest = Math.round(entry.ms - serverTotal);
		const other = Math.round(serverTotal - entry.server.filter((m) => m.name !== 'total').reduce((sum, m) => sum + (m.dur ?? 0), 0));
		if (other > 0) parts.push(`server ${other} ms`);
		if (rest > 0) parts.push(`network ${rest} ms`);
	}
	return parts.join(' · ');
}
