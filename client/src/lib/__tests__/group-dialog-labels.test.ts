import { appearance } from '../settings/appearance.svelte.js';
import { m } from '../paraglide/messages.js';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { render } from 'svelte/server';
import type { Component } from 'svelte';
import Host from './fixtures/tooltip-render-host.svelte';
import Roles from '../components/group/group-roles.svelte';
import Posts from '../components/group/group-posts-tab.svelte';
import BulkActions from '../components/group-moderation/bulk-actions.svelte';
import { groupModeration } from '../groups/group-moderation.svelte.js';

vi.mock('#lib/api/vrchat-auth.svelte.js', () => import('./helpers/mocks.js').then((m) => m.vrchatAuthModule()));
const permissions = vi.hoisted(() => ({ manage: false }));
vi.mock('#lib/groups/group-dialog.svelte.js', async (original) => ({
	...(await original<typeof import('#lib/groups/group-dialog.svelte.js')>()),
	hasGroupPermission: () => permissions.manage
}));

beforeEach(() => { appearance.appLanguage.value = 'zh-CN'; });
afterEach(() => { appearance.appLanguage.value = 'en'; });

function html(component: Component<any>, props: Record<string, unknown> = {}) {
	return render(Host, { props: { component, props } }).body;
}

test('the role title follows the management permission', () => {
	permissions.manage = false;
	expect(html(Roles, { groupId: 'grp_test' })).toContain(m.dialog_group_roles_view_header());
	permissions.manage = true;
	expect(html(Roles, { groupId: 'grp_test' })).toContain(m.dialog_group_roles_header());
});

test('post search keeps the total count even when nothing matches', () => {
	const body = html(Posts, { posts: [{ id: 'a', title: 'Title', text: 'Text' }], search: 'absent' });
	expect(body).toContain(m.dialog_group_posts_posts_count() + '1');
	expect(body).toContain(`placeholder="${m.dialog_group_posts_search_placeholder()}"`);
});

test('moderation labels distinguish removing a user from clearing the selection during progress', () => {
	groupModeration.toggle({ userId: 'usr_a', user: { id: 'usr_a', displayName: 'Alice' }, membershipStatus: 'member' }, true);
	groupModeration.progressCurrent = 1;
	groupModeration.progressTotal = 2;
	const body = html(BulkActions);
	expect(body).toContain(m.dialog_group_member_moderation_selected_users());
	expect(body).toContain(m.dialog_group_member_moderation_roles());
	expect(body).toContain(m.dialog_group_member_moderation_progress() + ' 1/2');
	expect(body).toContain('aria-label="Clear selection"');
	expect(body).toContain('aria-label="Remove Alice from selection"');
});
