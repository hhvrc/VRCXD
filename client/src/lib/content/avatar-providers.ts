import { readSetting } from '#lib/settings/settings-storage.js';

const REMOTE_PROVIDERS = ['https://api.avtrdb.com/v3/avatar/search/vrcx'];

export function avatarProviders(): string[] {
	return readSetting<boolean>('VRCX_avatarRemoteDatabase', true)
		? readSetting<string[]>('VRCX_avatarRemoteDatabaseProviderList', REMOTE_PROVIDERS)
		: [];
}
