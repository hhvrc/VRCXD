import { DatabaseSync } from 'node:sqlite';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { CONTROL_URL, expect, test, waitForSidebar } from './fixtures.js';

// The review of an original VRCX database against the server, in the Settings page: nothing is
// written until the import, and an overwrite of what the server holds needs a column and the table's
// name typed. The file is a made-up one with a single status change the two apps remember differently.

async function descriptions(): Promise<string[]> {
	return (await (await fetch(`${CONTROL_URL}/legacy/status-descriptions`)).json()) as string[];
}

test('the review makes an overwrite hard to do by accident and writes nothing before the import', async ({ page }) => {
	test.setTimeout(120_000);
	const response = await fetch(`${CONTROL_URL}/legacy/seed-status`, { method: 'POST' });
	expect(response.ok).toBe(true);
	const directory = mkdtempSync(join(tmpdir(), 'vrcx-e2e-legacy-'));
	const path = join(directory, 'VRCX.sqlite3');
	try {
		const db = new DatabaseSync(path);
		db.exec('CREATE TABLE configs (key TEXT PRIMARY KEY, value TEXT)');
		db.exec("INSERT INTO configs (key, value) VALUES ('config:lastuserloggedin', 'usr_e2e_me')");
		db.exec('CREATE TABLE usre2eme_feed_status (id INTEGER PRIMARY KEY, created_at TEXT, user_id TEXT, display_name TEXT, status TEXT, status_description TEXT, previous_status TEXT, previous_status_description TEXT)');
		const insert = db.prepare('INSERT INTO usre2eme_feed_status (created_at, user_id, display_name, status, status_description, previous_status, previous_status_description) VALUES (?, ?, ?, ?, ?, ?, ?)');
		insert.run('2026-11-01T10:00:00.000Z', 'usr_e2e_alice', 'Alice Example', 'busy', 'from the file', 'active', 'server before');
		insert.run('2026-11-01T11:00:00.000Z', 'usr_e2e_bob', 'Bob Example', 'active', 'same', 'busy', '');
		db.exec('CREATE TABLE avatar_tags (avatar_id TEXT, tag TEXT, color TEXT)');
		db.exec("INSERT INTO avatar_tags VALUES ('avtr_test', 'example-tag', '#abcdef')");
		db.close();

		await page.addInitScript(() => localStorage.setItem('VRCX_onboarding_welcome_seen', 'true'));
		await page.goto('/settings');
		await waitForSidebar(page);
		await page.getByRole('tab', { name: 'Advanced' }).click();
		await page.locator('input[type=file][accept*=".sqlite3"]').setInputFiles(path);
		await page.getByRole('button', { name: 'Upload', exact: true }).click();
		await page.getByRole('button', { name: 'Compare with this server' }).click();

		const row = page.getByTestId('compare-user_status_changes');
		await expect(row).toBeVisible({ timeout: 60_000 });
		await expect(row.getByRole('button', { name: '1', exact: true })).toBeVisible();

		const tags = page.getByTestId('compare-avatar_tags');
		await expect(tags.getByRole('radio')).toHaveCount(0);
		await tags.getByRole('button', { name: '1', exact: true }).click();
		await expect(page.getByTestId('legacy-compare')).toContainText('example-tag');

		// The default adds what is missing: no overwrite section, and the import is open.
		const importButton = page.getByRole('button', { name: 'Import', exact: true });
		await expect(page.getByTestId('overwrite-user_status_changes')).toHaveCount(0);
		await expect(importButton).toBeEnabled();

		await page.getByRole('radio', { name: 'user_status_changes: Overwrite fields that differ' }).click();
		const section = page.getByTestId('overwrite-user_status_changes');
		await expect(section).toContainText('only a backup of the database brings them back');
		// Chosen but not confirmed: the import waits.
		await expect(importButton).toBeDisabled();
		await section.getByRole('checkbox', { name: 'status_description', exact: true }).click();
		await expect(importButton).toBeDisabled();
		await section.getByRole('textbox').fill('user_status');
		await expect(importButton).toBeDisabled();
		await section.getByRole('textbox').fill('user_status_changes');
		await expect(importButton).toBeEnabled();

		// Nothing has been written by any of it.
		expect(await descriptions()).toEqual(['on the server', 'same']);

		await importButton.click();
		await expect(page.getByText(/Imported .* rows/)).toBeVisible({ timeout: 60_000 });
		expect(await descriptions()).toEqual(['from the file', 'same']);
	} finally {
		rmSync(directory, { recursive: true, force: true });
	}
});
