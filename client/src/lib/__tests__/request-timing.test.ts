import { describe, expect, test } from 'vitest';
import { describeSlowRequest, parseServerTiming, RingBuffer, slowRequest } from '../api/request-timing';

describe('Server-Timing', () => {
	test('reads what the server sends, phase by phase', () => {
		expect(parseServerTiming('pace;dur=0, lock;dur=0, vrchat;dur=312.4;desc="2 calls", db;dur=4.1;desc="1 query", redis;dur=0;desc="0 commands", total;dur=330.2')).toEqual([
			{ name: 'pace', dur: 0 },
			{ name: 'lock', dur: 0 },
			{ name: 'vrchat', dur: 312.4, desc: '2 calls' },
			{ name: 'db', dur: 4.1, desc: '1 query' },
			{ name: 'redis', dur: 0, desc: '0 commands' },
			{ name: 'total', dur: 330.2 }
		]);
	});

	test('a quoted description may hold commas, semicolons and escapes', () => {
		expect(parseServerTiming('cdn;desc="a, b; \\"c\\"";dur=5, app')).toEqual([
			{ name: 'cdn', dur: 5, desc: 'a, b; "c"' },
			{ name: 'app' }
		]);
	});

	test('a missing header or a metric that cannot be read costs only itself', () => {
		expect(parseServerTiming(null)).toEqual([]);
		expect(parseServerTiming('')).toEqual([]);
		expect(parseServerTiming('bad name;dur=1, db;dur=x, ok;DUR=2;dur=3')).toEqual([{ name: 'db' }, { name: 'ok', dur: 2 }]);
	});
});

describe('slow requests', () => {
	test('only requests at or over the threshold are kept', () => {
		expect(slowRequest('GET', '/1/a', 200, 999, null, 1)).toBeNull();
		expect(slowRequest('GET', '/1/a', 200, 1000.4, 'total;dur=900', 1)).toEqual({ at: 1, method: 'GET', path: '/1/a', status: 200, ms: 1000, server: [{ name: 'total', dur: 900 }] });
	});

	test('the ring keeps the newest, newest first', () => {
		const ring = new RingBuffer<number>(3);
		for (let i = 1; i <= 5; i++) ring.push(i);
		expect(ring.items).toEqual([5, 4, 3]);
		ring.clear();
		expect(ring.items).toEqual([]);
	});

	test('the description shows the phases that took time, the server rest and the network', () => {
		const entry = slowRequest('GET', '/1/x', 200, 1500, 'pace;dur=0, vrchat;dur=1100.4;desc="3 calls", db;dur=40;desc="12 queries", total;dur=1200', 1)!;
		expect(describeSlowRequest(entry)).toBe('vrchat 1100 ms (3 calls) · db 40 ms (12 queries) · server 60 ms · network 300 ms');
	});

	test('without a header there is nothing to describe', () => {
		expect(describeSlowRequest(slowRequest('GET', '/1/x', 200, 1500, null, 1)!)).toBe('');
	});
});
