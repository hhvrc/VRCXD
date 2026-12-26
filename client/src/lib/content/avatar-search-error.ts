import { ApiError } from '#lib/api/client.js';
import { m } from '#lib/paraglide/messages.js';

/**
 * What to say when a name search of an avatar database fails (upstream PR 1990). The server's
 * detail for a refusing database starts with its status, and a 403 is usually a blocked VPN.
 */
export function avatarSearchError(err: unknown, search: string, provider: string): string {
	const error = ApiError.from(err);
	if (error.type === 'Search.ProviderFailed' && error.message.startsWith('403 ')) return m.view_search_avatar_provider_blocked({ provider });
	return m.view_search_avatar_failed({ search, provider, error: error.message });
}
