import { beforeEach, describe, expect, test, vi } from 'vitest';
import { readFileSync } from 'node:fs';
import { render } from 'svelte/server';
import type { Component } from 'svelte';

const get = vi.hoisted(() => vi.fn());
vi.mock('../api/client.js', async (original) => ({ ...(await original<typeof import('../api/client.js')>()), api: { get, post: vi.fn() } }));

import BioLink from '../components/common/bio-link.svelte';
import LanguageFlag from '../components/common/language-flag.svelte';
import Location from '../components/instance/location.svelte';
import { formatDifference } from '../helpers/format.js';
import { compareInGame, moveGroupInOrder, normalizeGroupOrder } from '../groups/group-order.js';
import { languageClass } from '../people/user-display.js';
import Host from './fixtures/tooltip-render-host.svelte';

// Upstream issues and PRs whose behaviour lives in a client module. A title starting "upstream #n"
// is what upstream/coverage.py counts.

const html = <P extends Record<string, unknown>>(component: Component<P>, props: P) =>
	render(Host, { props: { component: component as unknown as Component<Record<string, unknown>>, props } }).body;

beforeEach(() => {
	get.mockReset();
	get.mockRejectedValue(new Error('unknown'));
});

// Users saw no bio links at all while the favicon service was unreachable.
describe('upstream #1029 #1031 a bio link stays visible when its icon does not load', () => {
	test('the link is an anchor with its address, and without a favicon a link icon stands in', () => {
		const body = html(BioLink, { link: 'not a url', fallback: true });
		expect(body).toContain('href="not a url"');
		expect(body).toContain('title="not a url"');
		expect(body).not.toContain('<img');
		expect(body).toContain('lucide-link');
	});
});

// Users saw a feed entry for a changed bio with no hint of what changed.
describe('upstream #972 a changed bio is shown with its differences marked', () => {
	test('the removed and the added words are marked and the rest is left as it was', () => {
		expect(formatDifference('I like cats', 'I like dogs', '+{{text}}', '-{{text}}')).toBe('I like -cats +dogs');
	});
});

// Clicking the group name beside a traveling friend's destination did nothing.
describe('upstream #903 a traveling friend headed to a group instance links to the group', () => {
	test('the group name links to its group page', () => {
		const body = html(Location, { location: 'traveling', traveling: 'wrld_12345:67890~group(grp_abc)~groupAccessType(members)~region(us)', link: true });
		expect(body).toContain('href="/group?id=grp_abc"');
	});
});

// Malay was drawn with another country's flag.
describe('upstream #816 #829 Malay shows the Malaysian flag', () => {
	test('the language code maps to the my flag and the flag exists in the stylesheet', () => {
		expect(languageClass('msa')).toBe('my');
		expect(html(LanguageFlag, { language: { key: 'msa', value: 'Malay' } })).toContain('flags mr-1 inline-block my');
		expect(readFileSync(new URL('../../app.css', import.meta.url), 'utf8')).toContain('.flags.my {');
	});
});

// Users wanted to order their own groups the way the game does, which only the game could.
describe('upstream #947 your group order can be edited', () => {
	test('a group moves to a new place, groups the order lacks follow, and the game sorts by that order', () => {
		const order = normalizeGroupOrder(['grp_b'], ['grp_a', 'grp_b', 'grp_c']);
		expect(order).toEqual(['grp_b', 'grp_a', 'grp_c']);
		expect(moveGroupInOrder(order, 'grp_c', 0)).toBe(true);
		expect(order).toEqual(['grp_c', 'grp_b', 'grp_a']);
		expect(['grp_a', 'grp_b', 'grp_c'].sort((a, b) => compareInGame(order, a, b))).toEqual(['grp_c', 'grp_b', 'grp_a']);
	});
});
