<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import SettingsGroup from '#lib/components/settings/settings-group.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import { Label } from '#lib/components/ui/label/index.js';
	import * as Select from '#lib/components/ui/select/index.js';
	import { Textarea } from '#lib/components/ui/textarea/index.js';
	import { downloadJson } from '#lib/helpers/download.js';
	import { copyText, toastError } from '#lib/helpers/feedback.js';
	import { customLogEditor as editor } from '#lib/settings/custom-logs.svelte.js';
	import {
		MAX_DELAY_SECONDS, MAX_PREVIEW_LINES, MAX_RULES, customLogsMember, exportCustomLogs, importCustomLogs, previewCustomLogs, previewText,
		ruleProblemText, sampleLines
	} from '#lib/settings/custom-logs.js';

	// The editor for the agent's custom game log lines (upstream issue #1974; the original has no such
	// rules). The browser cannot reach the PC's settings file, so the rules go in and out as text.
	let pasted = $state('');
	let importError = $state('');
	let fileInput = $state<HTMLInputElement | null>(null);
	// The sample is somebody's log: it goes with the page.
	let sample = $state('');
	let pickedWorld = $state('');

	const MAX_FILE_BYTES = 1024 * 1024;

	const worlds = $derived([...new Set(editor.rules.filter((_, i) => !editor.problems[i]).map((rule) => rule.world))]);
	const world = $derived(worlds.includes(pickedWorld) ? pickedWorld : (worlds[0] ?? ''));
	const preview = $derived(world ? previewCustomLogs(editor.rules, world, sample) : []);
	const cut = $derived(sampleLines(sample).length > MAX_PREVIEW_LINES);

	function importPasted(keep: boolean) {
		importError = editor.import(pasted, keep) ?? '';
		if (!importError) pasted = '';
	}

	/** Puts a file's rules in the box to look at first, and none of the settings beside them. */
	async function loadFile(event: Event & { currentTarget: HTMLInputElement }) {
		const input = event.currentTarget;
		const file = input.files?.[0];
		if (!file) return;
		try {
			if (file.size > MAX_FILE_BYTES) {
				importError = m.view_settings_custom_logs_import_too_large();
				return;
			}
			const result = importCustomLogs(await file.text());
			importError = 'error' in result ? result.error : '';
			if ('rules' in result) pasted = customLogsMember(result.rules);
		} catch (err) {
			toastError(err);
		} finally {
			// Picking the same file again is a change only when the input is empty.
			input.value = '';
		}
	}
</script>

<SettingsGroup title={m.view_settings_custom_logs_header()}>
	{#snippet description()}{m.view_settings_custom_logs_description()}{/snippet}
	{#each editor.rules as rule, i (rule)}
		{@const problem = editor.problems[i]}
		<div role="group" aria-labelledby="custom-log-rule-{i}" class="flex min-w-0 flex-col gap-2 border-b py-3">
			<div class="flex flex-wrap items-center justify-between gap-2">
				<strong id="custom-log-rule-{i}" class="text-sm">{m.view_settings_custom_logs_rule({ number: i + 1 })}</strong>
				<div class="flex gap-2">
					<Button size="sm" variant="ghost" disabled={i === 0} onclick={() => editor.moveUp(i)}>{m.view_settings_custom_logs_move_up()}</Button>
					<Button size="sm" variant="ghost" class="text-destructive" onclick={() => editor.remove(i)}>{m.common_actions_remove()}</Button>
				</div>
			</div>
			<Label for="custom-log-world-{i}">{m.view_settings_custom_logs_world()}</Label>
			<Input id="custom-log-world-{i}" bind:value={rule.world} placeholder="wrld_..." autocomplete="off" spellcheck={false} aria-invalid={problem === 'world'} />
			<Label for="custom-log-pattern-{i}">{m.view_settings_custom_logs_pattern()}</Label>
			<Input id="custom-log-pattern-{i}" bind:value={rule.pattern} placeholder="Player [#] Dealt (0,100) Damage to [#]" autocomplete="off" spellcheck={false}
				aria-invalid={!!problem && problem !== 'world' && problem !== 'delay'} />
			<Label for="custom-log-delay-{i}">{m.view_settings_custom_logs_delay()}</Label>
			<Input id="custom-log-delay-{i}" type="number" class="w-32" min={0} max={MAX_DELAY_SECONDS} step={1} bind:value={rule.delaySeconds} placeholder="1" aria-invalid={problem === 'delay'} />
			{#if problem}<p class="text-sm text-destructive" role="alert">{ruleProblemText(problem)}</p>{/if}
		</div>
	{:else}
		<p class="text-sm text-muted-foreground">{m.view_settings_custom_logs_empty()}</p>
	{/each}
	<div class="mt-2 flex flex-wrap items-center gap-2">
		<Button size="sm" variant="outline" disabled={editor.full} onclick={() => editor.add()}>{m.view_settings_custom_logs_add()}</Button>
		<Button size="sm" variant="outline" disabled={!editor.canExport} onclick={() => copyText(customLogsMember(editor.rules), m.view_settings_custom_logs_copied())}>{m.view_settings_custom_logs_copy()}</Button>
		<Button size="sm" variant="outline" disabled={!editor.canExport} onclick={() => downloadJson('vrcxd-custom-logs', exportCustomLogs(editor.rules))}>{m.view_settings_custom_logs_download()}</Button>
		<span class="text-xs text-muted-foreground">{m.view_settings_custom_logs_count({ count: editor.rules.length, max: MAX_RULES })}</span>
	</div>
	<p class="text-xs text-muted-foreground">{m.view_settings_custom_logs_export_help()}</p>

	<div class="mt-4 flex flex-col gap-2">
		<Label for="custom-logs-import">{m.view_settings_custom_logs_import()}</Label>
		<p class="text-xs text-muted-foreground">{m.view_settings_custom_logs_import_help()}</p>
		<Textarea id="custom-logs-import" class="max-h-60 font-mono" rows={3} bind:value={pasted} autocomplete="off" spellcheck={false} />
		{#if importError}<p class="text-sm text-destructive" role="alert">{importError}</p>{/if}
		<div class="flex flex-wrap gap-2">
			<Button size="sm" variant="outline" onclick={() => fileInput?.click()}>{m.view_settings_custom_logs_import_file()}</Button>
			<input bind:this={fileInput} type="file" accept=".json,application/json" class="hidden" onchange={loadFile} />
			{#if editor.rules.length}
				<Button size="sm" variant="outline" disabled={!pasted.trim()} onclick={() => importPasted(true)}>{m.view_settings_custom_logs_import_add()}</Button>
				<Button size="sm" variant="outline" disabled={!pasted.trim()} onclick={() => importPasted(false)}>{m.view_settings_custom_logs_import_replace()}</Button>
			{:else}
				<Button size="sm" variant="outline" disabled={!pasted.trim()} onclick={() => importPasted(false)}>{m.view_settings_custom_logs_import_run()}</Button>
			{/if}
		</div>
	</div>

	<div class="mt-4 flex flex-col gap-2">
		<Label for="custom-logs-sample">{m.view_settings_custom_logs_preview()}</Label>
		<p class="text-xs text-muted-foreground">{m.view_settings_custom_logs_preview_help()}</p>
		{#if worlds.length > 1}
			<Select.Root type="single" value={world} onValueChange={(v) => (pickedWorld = v)}>
				<Select.Trigger size="sm" class="max-w-full" aria-label={m.view_settings_custom_logs_preview_world()}>{world}</Select.Trigger>
				<Select.Content>
					{#each worlds as id (id)}<Select.Item value={id} label={id} />{/each}
				</Select.Content>
			</Select.Root>
		{/if}
		<Textarea id="custom-logs-sample" class="max-h-60 font-mono" rows={3} bind:value={sample} placeholder="Player Ann Dealt 50 Damage to Bob" autocomplete="off" spellcheck={false} />
		{#if sample.trim() && !world}<p class="text-sm text-muted-foreground">{m.view_settings_custom_logs_preview_no_rules()}</p>{/if}
		{#if preview.length}
			<ul class="flex max-h-60 flex-col gap-2 overflow-y-auto rounded-md border p-3 text-sm">
				{#each preview as item, i (i)}
					<li class="min-w-0">
						<div class="truncate font-mono text-xs text-muted-foreground">{item.line}</div>
						<div class="break-words {item.kind === 'event' ? '' : 'text-muted-foreground italic'}">{previewText(item)}</div>
					</li>
				{/each}
			</ul>
		{/if}
		{#if cut}<p class="text-xs text-muted-foreground">{m.view_settings_custom_logs_preview_cut({ max: MAX_PREVIEW_LINES })}</p>{/if}
	</div>
</SettingsGroup>
