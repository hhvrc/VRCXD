// Module doubles several test files share. vi.mock hoists its factory above the file's imports, so
// a test reaches these through an import inside the factory:
//   vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));

/** The account paths the client builds, as `accountPath` in api/client.ts. */
export const accountPath = (account: string, rest = '') => `/1/accounts/${encodeURIComponent(account)}${rest}`;

/** vrchat-auth.svelte.ts signed in as usr_me; a test may change `vrchatAuth.ownerUserId`. */
export function vrchatAuthModule() {
	const vrchatAuth = { ownerUserId: 'usr_me' };
	return { vrchatAuth, ownPath: (rest = '') => accountPath(vrchatAuth.ownerUserId, rest) };
}

/** A live topic that stays connecting and never sends anything. */
export function quietTopic() {
	return { value: undefined, status: 'connecting', listen: (listener: (value: unknown, status: string) => void) => (listener(undefined, 'connecting'), () => {}), release: () => {} };
}
