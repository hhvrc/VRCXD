import { describe, expect, test } from 'vitest';
import { render } from 'svelte/server';
import { createRawSnippet, type Component } from 'svelte';
import BioLink from '../components/common/bio-link.svelte';
import ClearableInput from '../components/common/clearable-input.svelte';
import LanguageFlag from '../components/common/language-flag.svelte';
import LoadFallback from '../components/details/load-fallback.svelte';
import LoginRequired from '../components/layout/login-required.svelte';
import RefreshButton from '../components/common/refresh-button.svelte';
import Host from './fixtures/tooltip-render-host.svelte';

// The small components several pages now share in place of their own copies, rendered on the
// server: what each draws for the props its callers pass.

const html = <P extends Record<string, unknown>>(component: Component<P>, props: P) =>
	render(Host, { props: { component: component as unknown as Component<Record<string, unknown>>, props } }).body;
const text = (body: string) => body.replace(/<!--.*?-->/g, '').replace(/<[^>]+>/g, '').replace(/\s+/g, ' ').trim();
const noop = () => {};

describe('login required', () => {
	test("the page's own sentence in a card", () => {
		const children = createRawSnippet(() => ({ render: () => '<span>Log in to see the feed</span>' }));
		const body = html(LoginRequired, { children });
		expect(body).toContain('<span>Log in to see the feed</span>');
		expect(body).toContain('data-slot="card"');
	});
});

describe('refresh button', () => {
	test('the label is the aria-label, and the title only with the title hint', () => {
		const plain = html(RefreshButton, { label: 'Refresh', loading: false, onclick: noop });
		expect(plain).toContain('aria-label="Refresh"');
		expect(plain).not.toContain('title="Refresh"');
		expect(plain).toContain('rounded-full');
		expect(html(RefreshButton, { label: 'Refresh', loading: false, onclick: noop, hint: 'title' })).toContain('title="Refresh"');
	});

	test('a spinner in place of the icon while it loads, and disabled', () => {
		const loading = html(RefreshButton, { label: 'Refresh', loading: true, onclick: noop });
		expect(loading).toContain('role="status"');
		expect(loading).toContain(' disabled=""');
		const idle = html(RefreshButton, { label: 'Refresh', loading: false, onclick: noop });
		expect(idle).not.toContain('role="status"');
		expect(idle).not.toContain(' disabled=""');
	});

	test('the tooltip hint puts the button in a tooltip trigger, with no title', () => {
		const body = html(RefreshButton, { label: 'Refresh', loading: false, onclick: noop, hint: 'tooltip', variant: 'outline' });
		expect(body).toContain('data-slot="tooltip-trigger"');
		expect(body).toContain('aria-label="Refresh"');
		expect(body).not.toContain('title="Refresh"');
	});
});

describe('bio link', () => {
	test("the site's favicon, opening the link in a new tab, the link as its title", () => {
		const body = html(BioLink, { link: 'https://example.com/me' });
		expect(body).toContain('href="https://example.com/me"');
		expect(body).toContain('target="_blank"');
		expect(body).toContain('title="https://example.com/me"');
		expect(body).toContain('src="https://icons.duckduckgo.com/ip2/example.com.ico"');
	});

	test('with the fallback, a link icon when there is no favicon', () => {
		const body = html(BioLink, { link: 'not a url', fallback: true });
		expect(body).not.toContain('<img');
		expect(body).toContain('lucide-link');
		expect(html(BioLink, { link: 'https://example.com', fallback: true })).toContain('<img');
	});

	test('as a tooltip the link has no title of its own', () => {
		const body = html(BioLink, { link: 'https://example.com', tooltip: true });
		expect(body).toContain('data-slot="tooltip-trigger"');
		expect(body).not.toContain('title="https://example.com"');
	});
});

describe('language flag', () => {
	test("the language's flag class", () => {
		const body = html(LanguageFlag, { language: { key: 'eng', value: 'English' } });
		expect(body).toMatch(/class="flags mr-1 inline-block \S+"/);
		expect(body).not.toContain('unknown');
		expect(html(LanguageFlag, { language: { key: 'zzz', value: 'Nothing' } })).toContain('flags mr-1 inline-block unknown');
	});
});

describe('load fallback', () => {
	test('a spinner while it loads', () => {
		const body = html(LoadFallback, { error: '', id: 'usr_x', refreshing: false, label: 'Refresh', onrefresh: noop });
		expect(body).toContain('role="status"');
		expect(text(body)).not.toContain('Refresh');
	});

	test('why it failed, the id to copy and a refresh that waits for the one under way', () => {
		const body = html(LoadFallback, { error: 'Not found', id: 'usr_x', refreshing: false, label: 'Refresh', onrefresh: noop });
		expect(text(body)).toContain('Not found');
		expect(text(body)).toContain('usr_x');
		expect(text(body)).toContain('Refresh');
		expect(body).not.toMatch(/ disabled=""><!---->Refresh/);
		expect(html(LoadFallback, { error: 'Not found', id: 'usr_x', refreshing: true, label: 'Refresh', onrefresh: noop })).toMatch(/ disabled=""><!---->Refresh/);
	});
});

describe('clearable input', () => {
	test('the x shows only with a value, and not while disabled', () => {
		expect(html(ClearableInput, { value: '' })).not.toContain('aria-label="Clear"');
		expect(html(ClearableInput, { value: 'ann', placeholder: 'Search' })).toContain('aria-label="Clear"');
		expect(html(ClearableInput, { value: 'ann', disabled: true })).not.toContain('aria-label="Clear"');
		expect(html(ClearableInput, { value: 'ann', class: 'w-62.5' })).toContain('class="relative w-62.5"');
	});
});
