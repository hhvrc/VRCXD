import { accountPath, api } from '#lib/api/client.js';
import { SvelteMap } from 'svelte/reactivity';
import { LoadOnce } from '#lib/helpers/load-once.js';

// The original's cachedConfig.sdkUnityVersion, read once per account. Undefined until it is known,
// so the Platform line does not filter before then; null when VRChat's config has none.
const versions = new SvelteMap<string, string | null>();
// Asked again the next time a pop-up opens when the read fails.
const asked = new LoadOnce();

export function sdkUnityVersion(account: string | null | undefined): string | null | undefined {
	if (!account) return undefined;
	asked.start(account, () => api.get<{ sdkUnityVersion?: string | null }>(accountPath(account, '/sdk-unity-version')).then((found) => versions.set(account, found?.sdkUnityVersion ?? null)));
	return versions.get(account);
}
