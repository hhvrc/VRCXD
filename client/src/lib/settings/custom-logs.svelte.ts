import { MAX_RULES, importCustomLogs, ruleProblem, type CustomLogRule } from './custom-logs.js';
import { m } from '#lib/paraglide/messages.js';

/**
 * The custom game log rules being edited. They are kept for as long as the page is open, so another
 * settings tab does not lose them, and nowhere else: neither the server nor this browser's storage
 * gets them, only the text the user copies or saves.
 */
export class CustomLogEditor {
	rules = $state<CustomLogRule[]>([]);
	readonly problems = $derived(this.rules.map(ruleProblem));
	readonly full = $derived(this.rules.length >= MAX_RULES);
	readonly canExport = $derived(this.rules.length > 0 && this.rules.length <= MAX_RULES && this.problems.every((problem) => !problem));

	/** A new rule starts in the last one's world: several rules for one world is the usual case. */
	add() {
		if (!this.full) this.rules.push({ world: this.rules.at(-1)?.world ?? '', pattern: '', delaySeconds: 1 });
	}

	remove(index: number) {
		this.rules.splice(index, 1);
	}

	/** The first rule that matches a line decides, so the order counts. */
	moveUp(index: number) {
		if (index > 0) this.rules.splice(index - 1, 2, this.rules[index], this.rules[index - 1]);
	}

	/** Takes the rules from text, in place of the ones here or after them. Returns why it could not. */
	import(text: string, keep: boolean): string | null {
		const result = importCustomLogs(text);
		if ('error' in result) return result.error;
		const rules = keep ? [...this.rules, ...result.rules] : result.rules;
		if (rules.length > MAX_RULES) return m.view_settings_custom_logs_too_many({ max: MAX_RULES });
		this.rules = rules;
		return null;
	}
}

export const customLogEditor = new CustomLogEditor();
