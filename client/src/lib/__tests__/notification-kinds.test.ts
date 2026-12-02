import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, test } from 'vitest';
import { DESKTOP_CONDITIONS, NOTY_CHANNELS, NOTY_FILTER_OPTIONS, PHOTON_FILTER_OPTIONS, WRIST_FILTER_OPTIONS, type FilterOption } from '../notifications/noty.js';

// The settings dialogs' filter tables against the table the server's NotificationKinds is held to
// as well (server/Common.Tests/NotificationKindsTableTests.cs): the original's feedFilters.js. A
// row here the server does not know would be ignored; a kind the server decides for that has no row
// here could not be set.
const tablePath = fileURLToPath(new URL('../../../../server/Common/Protos/notification-kinds.json', import.meta.url));

type Kind = { key: string; scopes: string[]; wristOnly?: boolean; photon?: boolean };
const table = JSON.parse(readFileSync(tablePath, 'utf8')) as { channels: string[]; conditions: string[]; kinds: Kind[] };

const rows = (options: FilterOption[]) => options.map((o) => ({ key: o.key, scopes: o.options }));
const kinds = (pick: (k: Kind) => boolean) => table.kinds.filter(pick).map((k) => ({ key: k.key, scopes: k.scopes }));

describe('notification filter tables', () => {
	test('the notification rows are the shared kinds that are neither wrist-only nor Photon', () => {
		expect(rows(NOTY_FILTER_OPTIONS)).toEqual(kinds((k) => !k.wristOnly && !k.photon));
	});

	test('the Photon rows are the shared Photon kinds', () => {
		expect(rows(PHOTON_FILTER_OPTIONS)).toEqual(kinds((k) => !!k.photon));
	});

	test('the wrist feed adds the wrist-only kinds in front', () => {
		expect(rows(WRIST_FILTER_OPTIONS)).toEqual([...kinds((k) => !!k.wristOnly), ...kinds((k) => !k.wristOnly && !k.photon)]);
	});

	test('the channels and conditions are the shared ones', () => {
		for (const c of NOTY_CHANNELS) expect(table.channels).toContain(c.value);
		expect(DESKTOP_CONDITIONS.map((c) => c.value)).toEqual(table.conditions);
	});
});
