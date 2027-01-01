import { SvelteMap } from 'svelte/reactivity';
import { accountPath, api } from '#lib/api/client.js';
import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
import { LoadOnce } from '#lib/helpers/load-once.js';

// The original's getCosmetics: VRChat's icon frame, profile effect and nameplate effect templates,
// read once per account, so the ids on users can be drawn.
export type CosmeticKind = 'iconFrame' | 'profileEffect' | 'nameplateEffect';
export type CosmeticAsset = { type: string; url: string; totalDurationMs?: number };
export type Cosmetic = {
	id: string;
	name?: string;
	assets: CosmeticAsset[];
	gradientStart?: string;
	gradientEnd?: string;
	/** Which of the three kinds it is (the preview card puts each in its place). */
	itemType?: string;
	/** What sells it: a store listing's preview is matched by these (upstream 71e5dce7). */
	productId?: string | null;
	publishedListings?: string[];
};
const KINDS: CosmeticKind[] = ['iconFrame', 'profileEffect', 'nameplateEffect'];

class Cosmetics {
	#templates = new SvelteMap<string, Cosmetic>();
	#loaded = new LoadOnce();
	/** Whether the window has focus: the original only animates cosmetics then. */
	focused = $state(typeof document === 'undefined' ? true : document.hasFocus());
	/** The account's Reduced Profile Animations (VRChat's clientConfig accessReduceDecorAnim). */
	reduceAnimations = $state(false);
	#configFor = '';

	/** The original's isAnimated: focused, and the account has not asked for reduced animations. */
	get animated(): boolean {
		this.#loadConfig();
		return this.focused && !this.reduceAnimations;
	}

	#loadConfig() {
		const account = vrchatAuth.ownerUserId;
		if (!account || this.#configFor === account) return;
		this.#configFor = account;
		api.get<{ accessReduceDecorAnim?: boolean }>(accountPath(account, '/client-config')).then(
			(config) => (this.reduceAnimations = config.accessReduceDecorAnim === true),
			() => (this.#configFor = '')
		);
	}

	/** The original's toggleReducedProfileAnimations, after its confirm. */
	async setReduceAnimations(account: string, value: boolean) {
		const config = await api.put<{ accessReduceDecorAnim?: boolean }>(accountPath(account, '/client-config'), { accessReduceDecorAnim: value });
		this.reduceAnimations = config.accessReduceDecorAnim === true;
	}

	constructor() {
		if (typeof window === 'undefined') return;
		window.addEventListener('focus', () => (this.focused = true));
		window.addEventListener('blur', () => (this.focused = false));
	}

	/** The template for an id, loading that kind's index the first time it is asked for. */
	get(kind: CosmeticKind, id: string | null | undefined): Cosmetic | undefined {
		if (!id) return undefined;
		this.#load(kind);
		return this.#templates.get(id);
	}

	/** A template of any kind by id: a bundle's contents name templates without their kind. */
	template(id: string | null | undefined): Cosmetic | undefined {
		if (!id) return undefined;
		for (const kind of KINDS) this.#load(kind);
		return this.#templates.get(id);
	}

	/** Every template of the three kinds, loading them the first time. */
	all(): Cosmetic[] {
		for (const kind of KINDS) this.#load(kind);
		return [...this.#templates.values()];
	}

	#load(kind: CosmeticKind) {
		const account = vrchatAuth.ownerUserId;
		if (!account) return;
		this.#loaded.start(`${account}:${kind}`, () =>
			api.get<Cosmetic[]>(accountPath(account, `/cosmetics/${kind}`)).then((list) => list.forEach((item) => this.#templates.set(item.id, item)))
		);
	}
}

export const cosmetics = new Cosmetics();
