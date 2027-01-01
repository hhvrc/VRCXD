import { readSetting, storeSetting } from '#lib/settings/settings-storage.js';

const REMOTE_PROVIDERS = ['https://api.avtrdb.com/v3/avatar/search/vrcx'];
export const AVATAR_REMOTE_DATABASE = 'VRCX_avatarRemoteDatabase';

// Keep the original Integrations setting, but require consent before forwarding file
// or author IDs. A provider selected for an explicit search is not consent.
export function remoteAvatarLookupEnabled() {
	return readSetting<unknown>(AVATAR_REMOTE_DATABASE, false) === true;
}

export function setRemoteAvatarLookup(enabled: boolean) {
	storeSetting(AVATAR_REMOTE_DATABASE, enabled);
}

export function* avatarProviders() {
	const providers = readSetting<unknown>('VRCX_avatarRemoteDatabaseProviderList', REMOTE_PROVIDERS);
	if (!Array.isArray(providers)) return;
	for (const provider of providers) {
		// The user can turn this off in another tab while awaiting a provider.
		if (!remoteAvatarLookupEnabled()) return;
		if (typeof provider === 'string' && provider.trim()) yield provider;
	}
}
