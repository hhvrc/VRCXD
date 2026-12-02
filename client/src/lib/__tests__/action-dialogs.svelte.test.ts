import { describe, expect, test, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/svelte';
import ActionDialogs from '../components/dialogs/action-dialogs.svelte';

// The shared confirm and prompt dialogs (the original's confirm and prompt modals), mounted into
// happy-dom. Their content is portalled into document.body, which is where the queries look.

const button = (name: string) => screen.getByRole('button', { name });

describe('the confirm dialog', () => {
	test('names its own title and buttons when the caller leaves them out', async () => {
		render(ActionDialogs, { confirming: { command: 'delete this avatar', run: () => {} } });

		const dialog = await screen.findByRole('dialog');
		expect(document.body.contains(dialog)).toBe(true);
		expect(screen.getByRole('heading', { name: 'Confirm' })).toBeTruthy();
		expect(dialog.textContent).toContain('Are you sure you want to delete this avatar?');
		expect(button('Cancel')).toBeTruthy();
		expect(button('Confirm')).toBeTruthy();
	});

	test("shows the caller's own title, description and button texts", async () => {
		render(ActionDialogs, {
			confirming: { title: 'Transfer Group Ownership', description: 'This cannot be undone.', confirmText: 'Transfer', cancelText: 'Copy Avatar IDs', run: () => {} }
		});

		const dialog = await screen.findByRole('dialog');
		expect(screen.getByRole('heading', { name: 'Transfer Group Ownership' })).toBeTruthy();
		expect(dialog.textContent).toContain('This cannot be undone.');
		expect(dialog.textContent).not.toContain('Are you sure');
		expect(button('Transfer')).toBeTruthy();
		expect(button('Copy Avatar IDs')).toBeTruthy();
		expect(screen.queryByRole('button', { name: 'Confirm' })).toBeNull();
	});

	test('confirm runs the action and does not cancel', async () => {
		const run = vi.fn();
		const oncancel = vi.fn();
		render(ActionDialogs, { confirming: { command: 'leave the group', run, oncancel } });

		await fireEvent.click(await screen.findByRole('button', { name: 'Confirm' }));

		expect(run).toHaveBeenCalledTimes(1);
		expect(oncancel).not.toHaveBeenCalled();
	});

	test('cancel closes the dialog and runs the cancel action, not the confirm one', async () => {
		const run = vi.fn();
		const oncancel = vi.fn();
		render(ActionDialogs, { confirming: { command: 'leave the group', run, oncancel } });

		await fireEvent.click(await screen.findByRole('button', { name: 'Cancel' }));

		expect(oncancel).toHaveBeenCalledTimes(1);
		expect(run).not.toHaveBeenCalled();
		await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
	});

	test('a busy dialog cannot be confirmed again', async () => {
		render(ActionDialogs, { confirming: { command: 'leave the group', run: () => {} }, busy: true });

		expect((await screen.findByRole('button', { name: 'Confirm' })).hasAttribute('disabled')).toBe(true);
	});
});

describe('the prompt dialog', () => {
	const prompting = (run: (value: string) => Promise<unknown>, value: string, more: object = {}) => ({
		title: 'Rename Instance',
		description: 'Enter a name',
		errorMessage: 'A name is required',
		value,
		run,
		...more
	});

	test('OK runs the action with the trimmed answer', async () => {
		const run = vi.fn(async (_value: string) => {});
		render(ActionDialogs, { prompting: prompting(run, '  Movie night  ') });

		expect(await screen.findByRole('heading', { name: 'Rename Instance' })).toBeTruthy();
		await fireEvent.click(button('OK'));

		expect(run).toHaveBeenCalledWith('Movie night');
		expect(screen.queryByText('A name is required')).toBeNull();
	});

	test('the answer typed into the box is the one returned', async () => {
		const run = vi.fn(async (_value: string) => {});
		render(ActionDialogs, { prompting: prompting(run, '', { confirmText: 'Save' }) });

		await fireEvent.input(await screen.findByRole('textbox'), { target: { value: ' Typed name ' } });
		await fireEvent.click(button('Save'));

		expect(run).toHaveBeenCalledWith('Typed name');
	});

	test('an empty answer is refused with the error message, unless allowed', async () => {
		const run = vi.fn(async (_value: string) => {});
		render(ActionDialogs, { prompting: prompting(run, '   ') });

		await fireEvent.click(await screen.findByRole('button', { name: 'OK' }));

		expect(run).not.toHaveBeenCalled();
		expect(screen.getByText('A name is required')).toBeTruthy();
	});

	test('cancel closes the prompt without running it', async () => {
		const run = vi.fn(async (_value: string) => {});
		render(ActionDialogs, { prompting: prompting(run, 'Movie night') });

		await fireEvent.click(await screen.findByRole('button', { name: 'Cancel' }));

		expect(run).not.toHaveBeenCalled();
		await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
	});
});
