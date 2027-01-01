<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Checkbox } from '#lib/components/ui/checkbox/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import * as RadioGroup from '#lib/components/ui/radio-group/index.js';
	import * as Table from '#lib/components/ui/table/index.js';
	import { ApiError } from '#lib/api/client.js';
	import { downloadReport, type LegacyCompare, type TableMode } from '#lib/settings/legacy-compare.svelte.js';

	// The review of a file against this server. The state and the rules are the module's
	// (legacy-compare.svelte.ts); this renders them. Nothing here writes: the choices go out with the import.
	let { review, disabled = false }: { review: LegacyCompare; disabled?: boolean } = $props();

	let error = $state('');
	let samplesOf = $state('');
	let sampleKind = $state<'sampleDiffers' | 'sampleOnlyInFile' | 'sampleOnlyOnServer'>('sampleDiffers');

	function toggleSamples(target: string, kind: typeof sampleKind) {
		samplesOf = samplesOf === target && sampleKind === kind ? '' : target;
		sampleKind = kind;
	}

	async function download(kind: 'json' | 'md') {
		error = '';
		try {
			await downloadReport(kind);
		} catch (err) {
			error = ApiError.from(err).message;
		}
	}

	const oneSided = ['sampleOnlyInFile', 'sampleOnlyOnServer'] as const;
	const modes: TableMode[] = ['add', 'skip', 'overwrite'];
	const modeLabel = (mode: TableMode) => (mode === 'add' ? m.view_settings_advanced_legacy_import_mode_add() : mode === 'skip' ? m.view_settings_advanced_legacy_import_mode_skip() : m.view_settings_advanced_legacy_import_mode_overwrite());
	const when = (at?: string | null) => (at ? new Date(at).toLocaleString() : '');
</script>

{#if review.comparison}
	<div class="flex flex-col gap-2" data-testid="legacy-compare">
		<div class="flex flex-wrap items-center justify-between gap-2">
			<span class="text-sm font-medium">{m.view_settings_advanced_legacy_import_review_header()}</span>
			<div class="flex gap-2">
				<Button size="sm" variant="outline" onclick={() => download('json')}>{m.view_settings_advanced_legacy_import_download_json()}</Button>
				<Button size="sm" variant="outline" onclick={() => download('md')}>{m.view_settings_advanced_legacy_import_download_markdown()}</Button>
			</div>
		</div>
		{#if review.comparison.liveComparisons?.length}
			<details class="rounded-md border p-2 text-xs">
				<summary class="cursor-pointer font-medium">{m.view_settings_advanced_legacy_import_review_live()}</summary>
				<p class="my-2 text-muted-foreground">{m.view_settings_advanced_legacy_import_review_live_hint()}</p>
				<Table.Root>
					<Table.Header>
						<Table.Row>
							<Table.Head>{m.view_settings_advanced_legacy_import_table_target()}</Table.Head>
							<Table.Head>{m.view_settings_advanced_legacy_import_review_matched()}</Table.Head>
							<Table.Head>{m.view_settings_advanced_legacy_import_review_differ()}</Table.Head>
							<Table.Head>{m.view_settings_advanced_legacy_import_review_only_file()}</Table.Head>
							<Table.Head>{m.view_settings_advanced_legacy_import_review_only_server()}</Table.Head>
						</Table.Row>
					</Table.Header>
					<Table.Body>
						{#each review.comparison.liveComparisons as table (table.target)}
							<Table.Row>
								<Table.Cell>{table.target}</Table.Cell>
								<Table.Cell>{table.matched.toLocaleString()}</Table.Cell>
								<Table.Cell>{table.differs.toLocaleString()}</Table.Cell>
								<Table.Cell>{table.onlyInFile.toLocaleString()}</Table.Cell>
								<Table.Cell>{table.onlyOnServer.toLocaleString()}</Table.Cell>
							</Table.Row>
						{/each}
					</Table.Body>
				</Table.Root>
			</details>
		{/if}
		<Table.Root class="text-xs">
			<Table.Header>
				<Table.Row>
					<Table.Head>{m.view_settings_advanced_legacy_import_table_target()}</Table.Head>
					<Table.Head class="text-right">{m.view_settings_advanced_legacy_import_review_matched()}</Table.Head>
					<Table.Head class="text-right">{m.view_settings_advanced_legacy_import_review_differ()}</Table.Head>
					<Table.Head class="text-right">{m.view_settings_advanced_legacy_import_review_only_file()}</Table.Head>
					<Table.Head class="text-right">{m.view_settings_advanced_legacy_import_review_only_server()}</Table.Head>
					<Table.Head>{m.view_settings_advanced_legacy_import_review_choice()}</Table.Head>
				</Table.Row>
			</Table.Header>
			<Table.Body>
				{#each review.comparison.comparisons as table (table.target)}
					{@const choice = review.choices[table.target]}
					<Table.Row data-testid={`compare-${table.target}`}>
						<Table.Cell>{table.target}</Table.Cell>
						<Table.Cell class="text-right">{table.matched.toLocaleString()}</Table.Cell>
						<Table.Cell class="text-right">
							{#if table.differs > 0}
								<button type="button" class="underline" onclick={() => toggleSamples(table.target, 'sampleDiffers')}>{table.differs.toLocaleString()}</button>
							{:else}0{/if}
						</Table.Cell>
						{#each oneSided as kind (kind)}
							{@const count = kind === 'sampleOnlyInFile' ? table.onlyInFile : table.onlyOnServer}
							<Table.Cell class="text-right">
								{#if table[kind]?.length}
									<button type="button" class="underline" onclick={() => toggleSamples(table.target, kind)}>{count.toLocaleString()}</button>
								{:else}{count.toLocaleString()}{/if}
							</Table.Cell>
						{/each}
						<Table.Cell>
							{#if choice}
							<RadioGroup.Root value={choice?.mode ?? 'add'} {disabled} onValueChange={(v) => review.setMode(table.target, v as TableMode)}>
								{#each modes.filter((mode) => mode !== 'overwrite' || (table.differs > 0 && review.overwritable(table).length > 0)) as mode (mode)}
									<label class="flex items-center gap-2">
										<RadioGroup.Item value={mode} aria-label={`${table.target}: ${modeLabel(mode)}`} />
										<span>{modeLabel(mode)}</span>
									</label>
								{/each}
							</RadioGroup.Root>
							{:else if table.windowless}
								<span class="text-muted-foreground">{m.view_settings_advanced_legacy_import_review_snapshot()}</span>
							{/if}
						</Table.Cell>
					</Table.Row>
					{#if table.windowFrom && table.windowTo}
						<Table.Row>
							<Table.Cell colspan={6} class="text-muted-foreground">
								{m.view_settings_advanced_legacy_import_review_window({ from: when(table.windowFrom), to: when(table.windowTo), offset: ((table.clockOffsetMs ?? 0) / 1000).toFixed(1) })}
								{#if table.onlyInFile > 0}
									<span class="block">{m.view_settings_advanced_legacy_import_review_only_file_split({ count: table.onlyInFile.toLocaleString(), down: (table.onlyInFileWhileDown ?? 0).toLocaleString(), up: (table.onlyInFileWhileUp ?? 0).toLocaleString(), before: (table.onlyInFileBeforeRecords ?? 0).toLocaleString() })}</span>
								{/if}
								{#each table.notes as note (note)}<span class="block">{note}</span>{/each}
							</Table.Cell>
						</Table.Row>
					{:else}
						<Table.Row>
							<Table.Cell colspan={6} class="text-muted-foreground">
								{table.windowless ? m.view_settings_advanced_legacy_import_review_windowless() : m.view_settings_advanced_legacy_import_review_no_window()}
								{#each table.notes as note (note)}<span class="block">{note}</span>{/each}
							</Table.Cell>
						</Table.Row>
					{/if}
					{#if samplesOf === table.target}
						<Table.Row>
							<Table.Cell colspan={6}>
								<div class="flex flex-col gap-1">
									{#each table[sampleKind].slice(0, 5) as row, index (index)}
										<div class="font-mono">
											{#if !table.windowless}{when(row.at)}{/if} {row.userId} {row.group.replaceAll('\u001f', ' / ')}
											{#if sampleKind !== 'sampleDiffers'}
												{#each Object.entries(sampleKind === 'sampleOnlyInFile' ? row.file : row.server) as [field, value] (field)}
													{#if value != null}<div>{field} · {value}</div>{/if}
												{/each}
											{/if}
											{#each row.differing as column (column)}
												<div>{column}: {m.view_settings_advanced_legacy_import_sample_here()} “{row.server[column] ?? ''}” · {m.view_settings_advanced_legacy_import_sample_file()} “{row.file[column] ?? ''}”</div>
											{/each}
										</div>
									{/each}
								</div>
							</Table.Cell>
						</Table.Row>
					{/if}
					{#if choice?.mode === 'overwrite'}
						<Table.Row data-testid={`overwrite-${table.target}`}>
							<Table.Cell colspan={6}>
								<div class="flex flex-col gap-2 rounded-md border border-destructive/60 p-3">
									<p class="text-sm text-destructive">{m.view_settings_advanced_legacy_import_overwrite_warning({ count: review.replacing(table).toLocaleString() })}</p>
									<span class="text-sm font-medium">{m.view_settings_advanced_legacy_import_overwrite_columns()}</span>
									{#each review.overwritable(table) as column (column.name)}
										<label class="flex items-center gap-2">
											<Checkbox checked={choice.columns.includes(column.name)} {disabled} aria-label={column.name} onCheckedChange={() => review.toggleColumn(table.target, column.name)} />
											<span>{column.name} ({(table.columns[column.name] ?? 0).toLocaleString()})</span>
											{#if column.filledFromVrchat}<span class="text-muted-foreground">· {m.view_settings_advanced_legacy_import_overwrite_refilled()}</span>{/if}
										</label>
									{/each}
									<label class="flex flex-col gap-1 text-sm">
										{m.view_settings_advanced_legacy_import_overwrite_type({ table: table.target })}
										<Input value={choice.typed} {disabled} autocomplete="off" spellcheck="false" oninput={(event) => review.type(table.target, event.currentTarget.value)} />
									</label>
								</div>
							</Table.Cell>
						</Table.Row>
					{/if}
				{/each}
			</Table.Body>
		</Table.Root>
		{#if review.unconfirmed.length > 0}
			<p class="text-sm text-destructive">{m.view_settings_advanced_legacy_import_overwrite_pending()}</p>
		{/if}
		{#if error}<p class="text-sm text-destructive">{error}</p>{/if}
	</div>
{/if}
