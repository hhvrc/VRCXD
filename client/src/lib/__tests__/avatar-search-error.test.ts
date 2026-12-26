import { describe, expect, test } from 'vitest';
import { ApiError } from '#lib/api/client.js';
import { avatarSearchError } from '../content/avatar-search-error.js';

const failed = (detail: string) => new ApiError(502, { type: 'Search.ProviderFailed', title: 'The avatar database failed', status: 502, detail }, detail);

describe('upstream #1990 a failing avatar database', () => {
	test('a 403 says the address may be blocked, without the page it answered', () => {
		const said = avatarSearchError(failed('403 <html>Forbidden</html>'), 'cat', 'https://db.test/');
		expect(said).toContain('https://db.test/');
		expect(said).toContain('VPN');
		expect(said).not.toContain('<html>');
	});

	test('anything else names the search, the provider and why', () => {
		const said = avatarSearchError(failed('500 down'), 'cat', 'https://db.test/');
		expect(said).toBe('Avatar search failed for cat with https://db.test/: 500 down');
	});
});
