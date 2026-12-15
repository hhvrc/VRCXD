import { describe, expect, test } from 'vitest';
import { gameLogSwitchAction } from '../settings/game-log-switch.js';

describe('the Disable GameLog switch', () => {
	test('upstream #1586 is refused while VRChat runs', () => {
		expect(gameLogSwitchAction(false, true)).toBe('refuse');
	});

	test('upstream #1586 asks before turning the game log off', () => {
		expect(gameLogSwitchAction(false, false)).toBe('confirm');
	});

	test('upstream #1586 turns it back on without asking', () => {
		expect(gameLogSwitchAction(true, false)).toBe('save');
	});
});
