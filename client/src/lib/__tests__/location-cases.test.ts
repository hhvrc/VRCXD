import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, test } from 'vitest';
import { accessTypeLabel, parseLocation, type ParsedLocation } from '../instances/location.js';

// parseLocation against the table the server's VrchatLocation.Parse is held to as well
// (server/Common.Tests/VrchatLocationTests.cs). The expected values are what the original's
// parseLocation returns. The table lives beside the websocket contract, the one folder whose
// changes run the checks of every part.
const tablePath = fileURLToPath(new URL('../../../../server/Common/Protos/location-cases.json', import.meta.url));

type LocationCase = { name: string; tag: string | null; note?: string; expect: Record<string, unknown> };

const table = JSON.parse(readFileSync(tablePath, 'utf8')) as { cases: LocationCase[] };

// How this parser answers each field of the table.
const read: Record<string, (L: ParsedLocation) => unknown> = {
	tag: (L) => L.tag,
	isOffline: (L) => L.isOffline,
	isPrivate: (L) => L.isPrivate,
	isTraveling: (L) => L.isTraveling,
	isRealInstance: (L) => L.isRealInstance,
	worldId: (L) => L.worldId,
	instanceId: (L) => L.instanceId,
	instanceName: (L) => L.instanceName,
	accessType: (L) => L.accessType,
	accessTypeName: (L) => L.accessTypeName,
	accessTypeLabel: (L) => accessTypeLabel(L.accessTypeName),
	userId: (L) => L.userId,
	groupId: (L) => L.groupId,
	groupAccessType: (L) => L.groupAccessType,
	region: (L) => L.region,
	canRequestInvite: (L) => L.canRequestInvite,
	strict: (L) => L.strict,
	ageGate: (L) => L.ageGate,
	shortName: (L) => L.shortName
};

// What the table holds for another parser: the client, as the original, does not read the nonce.
const notExposed = new Set(['nonce']);

describe('the shared location cases', () => {
	test('the table is there', () => {
		expect(table.cases.length).toBeGreaterThan(50);
		expect(new Set(table.cases.map((c) => c.name)).size).toBe(table.cases.length);
	});

	test.each(table.cases)('$name', ({ tag, expect: expected }) => {
		const L = parseLocation(tag);
		const actual: Record<string, unknown> = {};
		const wanted: Record<string, unknown> = {};
		for (const [field, value] of Object.entries(expected)) {
			if (notExposed.has(field)) continue;
			// A field nobody reads here is a mistake in the table or a parser that fell behind.
			expect(Object.keys(read)).toContain(field);
			actual[field] = read[field](L);
			wanted[field] = value;
		}
		expect(Object.keys(wanted)).toEqual(Object.keys(read));
		expect(actual).toEqual(wanted);
	});
});
