import { describe, expect, test } from 'vitest';
import { FEED_TYPE_LABELS, GAME_LOG_TYPE_LABELS } from '../activity/type-labels.js';
import { FEED_TYPES } from '../api/types.js';

// The words the game log page, the sessions view and the dashboard widgets showed before they
// shared these tables: the English must stay what it was.
describe('row type labels', () => {
	test('the game log types read as the original names them', () => {
		expect({ ...GAME_LOG_TYPE_LABELS }).toEqual({
			Location: 'Location',
			OnPlayerJoined: 'Player joined',
			OnPlayerLeft: 'Player left',
			PortalSpawn: 'Portal spawn',
			VideoPlay: 'Video play',
			Event: 'Event',
			External: 'External',
			StringLoad: 'String load',
			ImageLoad: 'Image load'
		});
	});

	test('every feed type has its own name', () => {
		expect(FEED_TYPES.map((type) => FEED_TYPE_LABELS[type])).toEqual(['GPS', 'Online', 'Offline', 'Status', 'Avatar', 'Bio']);
	});

	test('a type the table does not know has no label, so the caller shows the type itself', () => {
		expect(GAME_LOG_TYPE_LABELS['Unknown']).toBeUndefined();
	});
});
