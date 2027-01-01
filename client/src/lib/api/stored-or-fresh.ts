import { api, ApiError } from '#lib/api/client.js';

export type StoredOrFreshOptions = {
	/** Ask VRChat only when the server has no row (a 404); any other failure is thrown. Otherwise any failure asks VRChat. */
	onlyWhenMissing?: boolean;
	/** Send the account with the first read too, as the moderation tool's user lookups do. */
	storedWithAccount?: boolean;
	/** When VRChat's answer fails too, resolve undefined instead of throwing. */
	freshMayFail?: boolean;
};

/**
 * A user, world, avatar or group as the server has it, or, when it has none, fetched from VRChat
 * through the account (`refresh`), as the original's get calls go to VRChat each time.
 */
export async function getStoredOrFresh<T>(path: string, account: string | null | undefined, options: StoredOrFreshOptions = {}): Promise<T> {
	try {
		return await (options.storedWithAccount ? api.get<T>(path, { account }) : api.get<T>(path));
	} catch (err) {
		if (options.onlyWhenMissing && ApiError.from(err).status !== 404) throw err;
	}
	try {
		return await api.get<T>(path, { refresh: true, account });
	} catch (err) {
		if (options.freshMayFail) return undefined as T;
		throw err;
	}
}
