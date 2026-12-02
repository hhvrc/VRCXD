import { describe, expect, test } from 'vitest';
import { NOTIFICATION_POSITIONS, positionRadio } from '../notifications/notification-position.js';

describe('notification position radio', () => {
	test('the default topCenter shows the top radio', () => {
		expect(positionRadio('topCenter')).toBe('top');
	});

	test('bottomCenter shows the bottom radio', () => {
		expect(positionRadio('bottomCenter')).toBe('bottom');
	});

	test('every position the dialog offers shows its own radio', () => {
		for (const { value } of NOTIFICATION_POSITIONS) expect(positionRadio(value)).toBe(value);
	});

	test('every shown value is one of the radios', () => {
		const radios = new Set<string>(NOTIFICATION_POSITIONS.map((p) => p.value));
		for (const stored of ['topCenter', 'bottomCenter', ...radios]) expect(radios.has(positionRadio(stored))).toBe(true);
	});
});
