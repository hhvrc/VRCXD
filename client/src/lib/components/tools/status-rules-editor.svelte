<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import { onDestroy, untrack } from 'svelte';
	import { toast } from 'svelte-sonner';
	import ArrowDown from '@lucide/svelte/icons/arrow-down';
	import ArrowUp from '@lucide/svelte/icons/arrow-up';
	import Pencil from '@lucide/svelte/icons/pencil';
	import Plus from '@lucide/svelte/icons/plus';
	import Trash2 from '@lucide/svelte/icons/trash-2';
	import OptionPicker, { type PickerOption } from '#lib/components/common/option-picker.svelte';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import * as RadioGroup from '#lib/components/ui/radio-group/index.js';
	import * as Select from '#lib/components/ui/select/index.js';
	import { Switch } from '#lib/components/ui/switch/index.js';
	import { api, ApiError } from '#lib/api/client.js';
	import { ownPath } from '#lib/api/vrchat-auth.svelte.js';
	import { sidebarData } from '#lib/people/sidebar-data.svelte.js';
	import {
		emptySettings,
		isDirty,
		listsInOrder,
		MAX_RULE_NAME,
		MAX_RULES,
		MAX_STATUS_DESCRIPTION,
		moveRule,
		newRule,
		normalizeSettings,
		ordered,
		parseCount,
		removeRule,
		replaceRule,
		RULE_INSTANCE_TYPES,
		RULE_STATUSES,
		ruleProblem,
		saveBody,
		settingsProblem,
		timeZoneOptions,
		toggleWeekday,
		traceOf,
		withTimeZone,
		type RuleList,
		type RuleProblem,
		type StatusAutomationPreview,
		type StatusAutomationSettings,
		type StatusRule,
		type StatusRuleConditions,
		type StatusRuleOrder
	} from '#lib/settings/status-rules.js';

	// Status automation by rules, VRCXD's own, beside the original's AutoChangeStatusDialog (the
	// Alone / Company settings the dialog around this shows). The server stores and applies the
	// rules; this edits a draft, saves it whole, and shows the server's preview of the draft so the
	// rules can be seen working before they are saved.

	// Whether the stored rules decide the status, for the dialog to put its own settings aside.
	let { open, active = $bindable(false) }: { open: boolean; active?: boolean } = $props();

	const STATUS_TEXT: Record<string, { label: () => string; dot: string }> = {
		'join me': { label: m.dialog_user_status_join_me, dot: 'bg-sky-500' },
		active: { label: m.dialog_user_status_online, dot: 'bg-green-500' },
		'ask me': { label: m.dialog_user_status_ask_me, dot: 'bg-orange-500' },
		busy: { label: m.dialog_user_status_busy, dot: 'bg-red-500' }
	};
	const INSTANCE_TYPE_TEXT: Record<string, () => string> = {
		invite: m.dialog_launch_invite,
		'invite+': m.dialog_new_instance_access_type_invite_plus,
		friends: m.dialog_group_tags_friends,
		'friends+': m.dialog_new_instance_access_type_friend_plus,
		public: m.dialog_world_tags_public,
		// As the original's dialog names them.
		groupPublic: () => 'Group Public',
		groupPlus: () => 'Group Plus',
		groupOnly: () => 'Group Members'
	};
	const CONDITION_TEXT: Record<string, () => string> = {
		time: m.view_settings_general_automation_rules_condition_time,
		weekdays: m.view_settings_general_automation_rules_condition_weekdays,
		gameRunning: m.view_settings_general_automation_rules_condition_gameRunning,
		inInstance: m.view_settings_general_automation_rules_condition_inInstance,
		instanceTypes: m.view_settings_general_automation_rules_condition_instanceTypes,
		groupIds: m.view_settings_general_automation_rules_condition_groupIds,
		minPlayers: m.view_settings_general_automation_rules_condition_minPlayers,
		maxPlayers: m.view_settings_general_automation_rules_condition_maxPlayers,
		minFriends: m.view_settings_general_automation_rules_condition_minFriends,
		maxFriends: m.view_settings_general_automation_rules_condition_maxFriends,
		friendIds: m.view_settings_general_automation_rules_condition_friendIds,
		friendGroups: m.view_settings_general_automation_rules_condition_friendGroups,
		worldGroups: m.view_settings_general_automation_rules_condition_worldGroups
	};
	const PROBLEM_TEXT: Record<RuleProblem, () => string> = {
		nothingSet: m.view_settings_general_automation_rules_problem_nothingSet,
		descriptionTooLong: m.view_settings_general_automation_rules_problem_descriptionTooLong,
		nameTooLong: m.view_settings_general_automation_rules_problem_nameTooLong,
		timeIncomplete: m.view_settings_general_automation_rules_problem_timeIncomplete,
		timeNeeded: m.view_settings_general_automation_rules_problem_timeNeeded,
		playersRange: m.view_settings_general_automation_rules_problem_playersRange,
		friendsRange: m.view_settings_general_automation_rules_problem_friendsRange,
		countRange: m.view_settings_general_automation_rules_problem_countRange
	};
	// 1 January 2023 was a Sunday: day 0 of the server's weekdays.
	const WEEKDAYS = [0, 1, 2, 3, 4, 5, 6].map((day) => ({ day, label: new Intl.DateTimeFormat(undefined, { weekday: 'short', timeZone: 'UTC' }).format(new Date(Date.UTC(2023, 0, 1 + day))) }));

	type FavoriteGroups = { groups: { name: string; displayName: string }[] };

	let stored = $state<StatusAutomationSettings>(emptySettings());
	let draft = $state<StatusAutomationSettings>(emptySettings());
	let loaded = $state(false);
	let saving = $state(false);
	let error = $state('');
	let editing = $state('');
	let preview = $state<StatusAutomationPreview | null>(null);
	let friendOptions = $state<PickerOption[]>([]);
	let groupOptions = $state<PickerOption[]>([]);
	let friendGroupOptions = $state<{ value: string; label: string }[]>([]);
	let worldGroupOptions = $state<{ value: string; label: string }[]>([]);

	const browserZone = () => {
		try {
			return Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
		} catch {
			return 'UTC';
		}
	};
	const supportedZones = () => {
		try {
			return Intl.supportedValuesOf('timeZone');
		} catch {
			return [];
		}
	};
	const zoneOptions = $derived<PickerOption[]>(timeZoneOptions(supportedZones(), draft.timeZone).map((zone) => ({ value: zone, label: zone })));
	const problem = $derived(settingsProblem(draft));
	const dirty = $derived(isDirty(draft, stored));
	const rulesOf = (list: RuleList) => ordered(list === 'time' ? draft.timeRules : draft.contextRules);
	const joined = (values: string[], options: { value: string; label: string }[]) => values.map((v) => options.find((o) => o.value === v)?.label ?? v).join(', ');
	const instanceTypeOptions = RULE_INSTANCE_TYPES.map((value) => ({ value, get label() { return INSTANCE_TYPE_TEXT[value](); } }));

	// The original's group keys, with "world:" for VRChat's world groups as its $groupKey has it.
	const keyed = (prefix: string, favorites: FavoriteGroups, locals: { name: string }[]) => [
		...favorites.groups.map((g) => ({ value: `${prefix}:${g.name}`, label: g.displayName || g.name })),
		...locals.map((g) => ({ value: `local:${g.name}`, label: g.name }))
	];

	async function load() {
		error = '';
		try {
			const fetched = withTimeZone(normalizeSettings(await api.get<StatusAutomationSettings>(ownPath('/status-automation'))), browserZone());
			stored = fetched;
			draft = fetched;
			active = fetched.enabled;
			loaded = true;
		} catch (err) {
			error = ApiError.from(err).message;
			return;
		}
		// What the pickers offer. A list that does not come leaves its picker empty; the rules still load.
		const [friends, friendGroups, localFriendGroups, worldGroups, localWorldGroups, groups] = await Promise.allSettled([
			sidebarData.ensureFriends(),
			api.get<FavoriteGroups>(ownPath('/favorites'), { type: 'friend' }),
			api.get<{ name: string }[]>(ownPath('/favorites/local/groups'), { type: 'Friend' }),
			api.get<FavoriteGroups>(ownPath('/favorites'), { type: 'world' }),
			api.get<{ name: string }[]>(ownPath('/favorites/local/groups'), { type: 'World' }),
			api.get<{ groups: { id: string; name: string; iconUrl?: string | null }[] }>(ownPath('/instances/options'))
		]);
		const failed = [friends, friendGroups, localFriendGroups, worldGroups, localWorldGroups, groups].find((r) => r.status === 'rejected');
		if (failed?.status === 'rejected') error = ApiError.from(failed.reason).message;
		if (friends.status === 'fulfilled') friendOptions = friends.value.map((f) => ({ value: f.userId, label: f.displayName, image: f.thumbnailImageUrl ?? null }));
		if (friendGroups.status === 'fulfilled') friendGroupOptions = keyed('friend', friendGroups.value, localFriendGroups.status === 'fulfilled' ? localFriendGroups.value : []);
		if (worldGroups.status === 'fulfilled') worldGroupOptions = keyed('world', worldGroups.value, localWorldGroups.status === 'fulfilled' ? localWorldGroups.value : []);
		if (groups.status === 'fulfilled') groupOptions = groups.value.groups.map((g) => ({ value: g.id, label: g.name, image: g.iconUrl ?? null }));
	}

	$effect(() => {
		if (open) untrack(load);
	});

	// The preview follows the draft, a moment after the last change, and the clock while the dialog is open.
	let previewTimer: ReturnType<typeof setTimeout> | undefined;
	let previewRun = 0;
	async function refreshPreview(body: StatusAutomationSettings = saveBody(draft)) {
		if (!loaded || settingsProblem(body)) return;
		const run = ++previewRun;
		try {
			const answer = await api.post<StatusAutomationPreview>(ownPath('/status-automation/preview'), body);
			if (run === previewRun) preview = answer;
		} catch (err) {
			if (run === previewRun) error = ApiError.from(err).message;
		}
	}
	$effect(() => {
		if (!open || !loaded) return;
		// Read here, so every change to the draft runs this again.
		const body = saveBody(draft);
		clearTimeout(previewTimer);
		previewTimer = setTimeout(() => refreshPreview(body), 400);
	});
	$effect(() => {
		if (!open) return;
		const clock = setInterval(() => refreshPreview(), 20_000);
		return () => clearInterval(clock);
	});
	onDestroy(() => clearTimeout(previewTimer));

	async function save(next: StatusAutomationSettings = draft) {
		draft = next;
		if (settingsProblem(next) || saving) return;
		saving = true;
		try {
			const saved = normalizeSettings(await api.put<StatusAutomationSettings>(ownPath('/status-automation'), saveBody(next)));
			stored = saved;
			draft = saved;
			active = saved.enabled;
			error = '';
			toast.success(m.view_settings_general_automation_rules_saved());
		} catch (err) {
			error = ApiError.from(err).message;
		} finally {
			saving = false;
		}
	}

	const setRules = (list: RuleList, rules: StatusRule[]) => (draft = list === 'time' ? { ...draft, timeRules: rules } : { ...draft, contextRules: rules });
	const listRules = (list: RuleList) => (list === 'time' ? draft.timeRules : draft.contextRules);
	const change = (list: RuleList, rule: StatusRule, changes: Partial<StatusRule>) => setRules(list, replaceRule(listRules(list), { ...rule, ...changes }));
	const when = (list: RuleList, rule: StatusRule, changes: Partial<StatusRuleConditions>) => change(list, rule, { conditions: { ...rule.conditions, ...changes } });

	function add(list: RuleList) {
		const id = globalThis.crypto?.randomUUID?.() ?? `rule-${Date.now()}-${Math.round(Math.random() * 1e6)}`;
		const name = list === 'time' ? m.view_settings_general_automation_rules_new_time_rule() : m.view_settings_general_automation_rules_new_context_rule();
		setRules(list, [...listRules(list), newRule(list, listRules(list), id, name)]);
		editing = id;
	}

	const tri = (value: boolean | null | undefined) => (value == null ? 'either' : value ? 'yes' : 'no');
	const fromTri = (value: string) => (value === 'either' ? null : value === 'yes');

	function outcomeText(rule: StatusRule): string {
		const trace = traceOf(preview, rule.id);
		if (!trace) return '';
		if (trace.outcome === 'disabled') return m.view_settings_general_automation_rules_outcome_disabled();
		if (trace.outcome === 'notReached') return m.view_settings_general_automation_rules_outcome_not_reached();
		if (trace.outcome === 'failed')
			return m.view_settings_general_automation_rules_outcome_failed({ conditions: trace.failed.map((f) => CONDITION_TEXT[f]?.() ?? f).join(', ') });
		return trace.claimed.length ? m.view_settings_general_automation_rules_outcome_matched() : m.view_settings_general_automation_rules_outcome_matched_nothing();
	}

	function setsText(rule: StatusRule): string {
		const parts: string[] = [];
		if (rule.status != null) parts.push(STATUS_TEXT[rule.status]?.label() ?? rule.status);
		if (rule.statusDescription != null) parts.push(`"${rule.statusDescription}"`);
		if (rule.inviteAutoReply != null)
			parts.push(rule.inviteAutoReply ? m.view_settings_general_automation_rules_invite_reply_on() : m.view_settings_general_automation_rules_invite_reply_off());
		return parts.join(' · ');
	}
</script>

{#snippet statusLabel(value: string)}
	<span class="inline-flex items-center gap-2"><span class="size-2 rounded-full {STATUS_TEXT[value]?.dot}"></span>{STATUS_TEXT[value]?.label() ?? value}</span>
{/snippet}

{#snippet multiSelect(values: string[], options: { value: string; label: string }[], placeholder: string, onchange: (v: string[]) => void)}
	<Select.Root type="multiple" value={values} onValueChange={onchange}>
		<Select.Trigger size="sm" class="w-full"><span class="truncate {values.length ? '' : 'text-muted-foreground'}">{values.length ? joined(values, options) : placeholder}</span></Select.Trigger>
		<Select.Content>
			{#each options as option (option.value)}
				<Select.Item value={option.value}>{option.label}</Select.Item>
			{/each}
		</Select.Content>
	</Select.Root>
{/snippet}

{#snippet triSelect(value: boolean | null | undefined, yes: string, no: string, onchange: (v: boolean | null) => void)}
	<Select.Root type="single" value={tri(value)} onValueChange={(v) => onchange(fromTri(v))}>
		<Select.Trigger size="sm" class="w-full">{value == null ? m.view_settings_general_automation_rules_either() : value ? yes : no}</Select.Trigger>
		<Select.Content>
			<Select.Item value="either">{m.view_settings_general_automation_rules_either()}</Select.Item>
			<Select.Item value="yes">{yes}</Select.Item>
			<Select.Item value="no">{no}</Select.Item>
		</Select.Content>
	</Select.Root>
{/snippet}

{#snippet countRange(label: string, min: number | null | undefined, max: number | null | undefined, onmin: (v: number | null) => void, onmax: (v: number | null) => void)}
	<div class="flex flex-col gap-1">
		<span>{label}</span>
		<div class="flex items-center gap-2">
			<span class="text-xs text-muted-foreground">{m.view_settings_general_automation_rules_at_least()}</span>
			<Input type="number" min="0" class="h-8 w-20" value={min ?? ''} aria-label="{label}: {m.view_settings_general_automation_rules_at_least()}" onchange={(e) => onmin(parseCount(e.currentTarget.value))} />
			<span class="text-xs text-muted-foreground">{m.view_settings_general_automation_rules_at_most()}</span>
			<Input type="number" min="0" class="h-8 w-20" value={max ?? ''} aria-label="{label}: {m.view_settings_general_automation_rules_at_most()}" onchange={(e) => onmax(parseCount(e.currentTarget.value))} />
		</div>
	</div>
{/snippet}

{#snippet ruleForm(list: RuleList, rule: StatusRule)}
	{@const c = rule.conditions}
	<div class="flex flex-col gap-3 border-t pt-3">
		<label class="flex flex-col gap-1">
			<span>{m.view_settings_general_automation_rules_name()}</span>
			<Input value={rule.name} maxlength={MAX_RULE_NAME} class="h-8" onchange={(e) => change(list, rule, { name: e.currentTarget.value })} />
		</label>

		<span class="font-medium">{m.view_settings_general_automation_rules_sets()}</span>
		<div class="flex flex-col gap-1">
			<span>{m.view_settings_general_automation_rules_status()}</span>
			<Select.Root type="single" value={rule.status ?? 'unchanged'} onValueChange={(v) => change(list, rule, { status: v === 'unchanged' ? null : v })}>
				<Select.Trigger size="sm" class="w-full">
					{#if rule.status}{@render statusLabel(rule.status)}{:else}{m.view_settings_general_automation_rules_unchanged()}{/if}
				</Select.Trigger>
				<Select.Content>
					<Select.Item value="unchanged">{m.view_settings_general_automation_rules_unchanged()}</Select.Item>
					{#each RULE_STATUSES as status (status)}
						<Select.Item value={status}>{@render statusLabel(status)}</Select.Item>
					{/each}
				</Select.Content>
			</Select.Root>
		</div>
		<div class="flex items-center justify-between gap-2">
			<span>{m.view_settings_general_automation_change_status_description()}</span>
			<Switch checked={rule.statusDescription != null} aria-label={m.view_settings_general_automation_change_status_description()} onCheckedChange={(v) => change(list, rule, { statusDescription: v ? '' : null })} />
		</div>
		{#if rule.statusDescription != null}
			<Input value={rule.statusDescription} maxlength={MAX_STATUS_DESCRIPTION} class="h-8" placeholder={m.view_settings_general_automation_status_description_placeholder()} onchange={(e) => change(list, rule, { statusDescription: e.currentTarget.value })} />
		{/if}
		<div class="flex flex-col gap-1">
			<span>{m.view_settings_general_automation_rules_invite_reply()}</span>
			<Select.Root type="single" value={rule.inviteAutoReply == null ? 'unchanged' : rule.inviteAutoReply ? 'on' : 'off'} onValueChange={(v) => change(list, rule, { inviteAutoReply: v === 'unchanged' ? null : v === 'on' })}>
				<Select.Trigger size="sm" class="w-full">
					{rule.inviteAutoReply == null ? m.view_settings_general_automation_rules_unchanged() : rule.inviteAutoReply ? m.view_settings_general_automation_rules_invite_reply_on() : m.view_settings_general_automation_rules_invite_reply_off()}
				</Select.Trigger>
				<Select.Content>
					<Select.Item value="unchanged">{m.view_settings_general_automation_rules_unchanged()}</Select.Item>
					<Select.Item value="on">{m.view_settings_general_automation_rules_invite_reply_on()}</Select.Item>
					<Select.Item value="off">{m.view_settings_general_automation_rules_invite_reply_off()}</Select.Item>
				</Select.Content>
			</Select.Root>
		</div>
		<div class="flex items-center justify-between gap-2">
			<span>{m.view_settings_general_automation_rules_stop()}</span>
			<Switch checked={rule.stopProcessing} aria-label={m.view_settings_general_automation_rules_stop()} onCheckedChange={(v) => change(list, rule, { stopProcessing: v })} />
		</div>

		<span class="font-medium">{m.view_settings_general_automation_rules_when()}</span>
		<div class="flex flex-wrap items-center gap-2">
			<span>{m.view_settings_general_automation_rules_time_window()}</span>
			<Input type="time" class="h-8 w-28" value={c.timeStart ?? ''} aria-label={m.view_settings_general_automation_rules_time_window()} onchange={(e) => when(list, rule, { timeStart: e.currentTarget.value || null })} />
			<span>{m.view_settings_general_automation_rules_time_window_and()}</span>
			<Input type="time" class="h-8 w-28" value={c.timeEnd ?? ''} aria-label={m.view_settings_general_automation_rules_time_window_and()} onchange={(e) => when(list, rule, { timeEnd: e.currentTarget.value || null })} />
		</div>
		<div class="flex flex-col gap-1">
			<span>{m.view_settings_general_automation_rules_weekdays()}</span>
			<div class="flex flex-wrap gap-1">
				{#each WEEKDAYS as weekday (weekday.day)}
					<Button size="xs" variant={c.weekdays.includes(weekday.day) ? 'default' : 'outline'} aria-pressed={c.weekdays.includes(weekday.day)} onclick={() => when(list, rule, { weekdays: toggleWeekday(c.weekdays, weekday.day) })}>{weekday.label}</Button>
				{/each}
			</div>
		</div>

		{#if list === 'context'}
			<div class="grid grid-cols-2 gap-2">
				<div class="flex flex-col gap-1">
					<span>{m.view_settings_general_automation_rules_game()}</span>
					{@render triSelect(c.gameRunning, m.view_settings_general_automation_rules_game_running(), m.view_settings_general_automation_rules_game_not_running(), (v) => when(list, rule, { gameRunning: v }))}
				</div>
				<div class="flex flex-col gap-1">
					<span>{m.view_settings_general_automation_rules_in_instance()}</span>
					{@render triSelect(c.inInstance, m.view_settings_general_automation_rules_yes(), m.view_settings_general_automation_rules_no(), (v) => when(list, rule, { inInstance: v }))}
				</div>
			</div>
			<div class="flex flex-col gap-1">
				<span>{m.view_settings_general_automation_allowed_instance_types()}</span>
				{@render multiSelect(c.instanceTypes, instanceTypeOptions, m.view_settings_general_automation_instance_type_placeholder(), (v) => when(list, rule, { instanceTypes: v }))}
			</div>
			<div class="flex flex-col gap-1">
				<span>{m.view_settings_general_automation_rules_instance_group()}</span>
				<OptionPicker options={groupOptions} multiple placeholder={m.view_settings_general_automation_rules_instance_group_placeholder()} bind:values={() => c.groupIds, (v) => when(list, rule, { groupIds: v })} />
			</div>
			{@render countRange(m.view_settings_general_automation_rules_players(), c.minPlayers, c.maxPlayers, (v) => when(list, rule, { minPlayers: v }), (v) => when(list, rule, { maxPlayers: v }))}
			{@render countRange(m.view_settings_general_automation_rules_friends(), c.minFriends, c.maxFriends, (v) => when(list, rule, { minFriends: v }), (v) => when(list, rule, { maxFriends: v }))}
			<div class="flex flex-col gap-1">
				<span>{m.view_settings_general_automation_rules_friend_present()}</span>
				<OptionPicker options={friendOptions} multiple placeholder={m.view_settings_general_automation_rules_friend_present_placeholder()} bind:values={() => c.friendIds, (v) => when(list, rule, { friendIds: v })} />
			</div>
			<div class="flex flex-col gap-1">
				<span>{m.view_settings_general_automation_rules_friend_groups()}</span>
				{@render multiSelect(c.friendGroups, friendGroupOptions, m.view_settings_general_automation_auto_change_status_groups_placeholder(), (v) => when(list, rule, { friendGroups: v }))}
			</div>
			<div class="flex flex-col gap-1">
				<span>{m.view_settings_general_automation_rules_world_groups()}</span>
				{@render multiSelect(c.worldGroups, worldGroupOptions, m.view_settings_general_automation_auto_change_status_groups_placeholder(), (v) => when(list, rule, { worldGroups: v }))}
			</div>
		{/if}
	</div>
{/snippet}

{#snippet ruleList(list: RuleList)}
	{@const rules = rulesOf(list)}
	<div class="flex flex-col gap-2" data-testid="status-rules-{list}">
		<div class="flex items-center justify-between gap-2">
			<span class="font-medium">{list === 'time' ? m.view_settings_general_automation_rules_time_rules() : m.view_settings_general_automation_rules_context_rules()}</span>
			<Button size="xs" variant="outline" disabled={rules.length >= MAX_RULES} onclick={() => add(list)}><Plus />{m.view_settings_general_automation_rules_add()}</Button>
		</div>
		{#each rules as rule, index (rule.id)}
			{@const wrong = ruleProblem(rule, list)}
			{@const trace = traceOf(preview, rule.id)}
			<div class="flex flex-col gap-2 rounded-md border p-2 {trace?.outcome === 'matched' && trace.claimed.length ? 'border-primary' : ''}">
				<div class="flex items-center gap-2">
					<Switch checked={rule.enabled} aria-label={m.view_settings_general_automation_rules_enabled()} onCheckedChange={(v) => change(list, rule, { enabled: v })} />
					<div class="flex min-w-0 flex-1 flex-col">
						<span class="truncate font-medium">{rule.name || setsText(rule)}</span>
						<span class="truncate text-xs text-muted-foreground">{setsText(rule)}</span>
					</div>
					<Button size="icon-xs" variant="ghost" disabled={index === 0} aria-label={m.view_settings_general_automation_rules_move_up()} onclick={() => setRules(list, moveRule(listRules(list), rule.id, -1))}><ArrowUp /></Button>
					<Button size="icon-xs" variant="ghost" disabled={index === rules.length - 1} aria-label={m.view_settings_general_automation_rules_move_down()} onclick={() => setRules(list, moveRule(listRules(list), rule.id, 1))}><ArrowDown /></Button>
					<Button size="icon-xs" variant={editing === rule.id ? 'secondary' : 'ghost'} aria-label={m.view_settings_general_automation_rules_edit()} aria-expanded={editing === rule.id} onclick={() => (editing = editing === rule.id ? '' : rule.id)}><Pencil /></Button>
					<Button size="icon-xs" variant="ghost" aria-label={m.common_actions_delete()} onclick={() => setRules(list, removeRule(listRules(list), rule.id))}><Trash2 /></Button>
				</div>
				{#if wrong}
					<p class="text-xs text-destructive">{PROBLEM_TEXT[wrong]()}</p>
				{:else if outcomeText(rule)}
					<p class="text-xs text-muted-foreground">{outcomeText(rule)}</p>
				{/if}
				{#if editing === rule.id}{@render ruleForm(list, rule)}{/if}
			</div>
		{:else}
			<p class="text-xs text-muted-foreground">{m.view_settings_general_automation_rules_none()}</p>
		{/each}
	</div>
{/snippet}

{#snippet claim(label: string, value: string | undefined, rule: string | undefined)}
	<div class="flex justify-between gap-2">
		<span class="text-muted-foreground">{label}</span>
		<span class="text-right">{value === undefined ? m.view_settings_general_automation_rules_preview_free() : m.view_settings_general_automation_rules_preview_claimed({ value, rule: rule ?? '' })}</span>
	</div>
{/snippet}

{#if error}<p class="text-xs text-destructive">{error}</p>{/if}
{#if loaded}
	<div class="flex flex-col gap-4 text-sm">
		<div class="flex flex-col gap-2">
			<span class="font-medium">{m.view_settings_general_automation_rules_mode()}</span>
			<RadioGroup.Root class="flex gap-4" value={draft.enabled ? 'rules' : 'simple'} disabled={saving} onValueChange={(v) => save({ ...draft, enabled: v === 'rules' })}>
				<label class="flex items-center gap-2"><RadioGroup.Item value="simple" />{m.view_settings_general_automation_rules_mode_simple()}</label>
				<label class="flex items-center gap-2"><RadioGroup.Item value="rules" />{m.view_settings_general_automation_rules_mode_rules()}</label>
			</RadioGroup.Root>
			{#if draft.enabled}<p class="text-xs text-muted-foreground">{m.view_settings_general_automation_rules_mode_hint()}</p>{/if}
		</div>

		{#if draft.enabled}
			<div class="grid grid-cols-2 gap-2">
				<div class="flex flex-col gap-1" title={m.view_settings_general_automation_rules_time_zone_hint()}>
					<span>{m.view_settings_general_automation_rules_time_zone()}</span>
					<OptionPicker options={zoneOptions} placeholder={m.view_settings_general_automation_rules_time_zone()} bind:values={() => (draft.timeZone ? [draft.timeZone] : []), (v) => (draft = { ...draft, timeZone: v[0] ?? draft.timeZone })} />
				</div>
				<div class="flex flex-col gap-1">
					<span>{m.view_settings_general_automation_rules_order()}</span>
					<Select.Root type="single" value={draft.order} onValueChange={(v) => (draft = { ...draft, order: v as StatusRuleOrder })}>
						<Select.Trigger size="sm" class="w-full">{draft.order === 'timeFirst' ? m.view_settings_general_automation_rules_order_time_first() : m.view_settings_general_automation_rules_order_context_first()}</Select.Trigger>
						<Select.Content>
							<Select.Item value="contextFirst">{m.view_settings_general_automation_rules_order_context_first()}</Select.Item>
							<Select.Item value="timeFirst">{m.view_settings_general_automation_rules_order_time_first()}</Select.Item>
						</Select.Content>
					</Select.Root>
				</div>
			</div>
			<p class="text-xs text-muted-foreground">{m.view_settings_general_automation_rules_order_hint()}</p>

			<!-- In the order they are asked, so the page reads top to bottom as the evaluation runs. -->
			{#each listsInOrder(draft.order) as list (list)}
				{@render ruleList(list)}
			{/each}

			{#if preview}
				{@const e = preview.evaluation}
				<div class="flex flex-col gap-1 rounded-md border bg-muted/40 p-2" data-testid="status-rules-preview">
					<span class="font-medium">{m.view_settings_general_automation_rules_preview()}</span>
					<span class="text-xs text-muted-foreground">
						{m.view_settings_general_automation_rules_preview_time({ time: e.localTime.replace('T', ' '), zone: e.timeZone })} ·
						{preview.context.location
							? m.view_settings_general_automation_rules_preview_in_instance({ type: INSTANCE_TYPE_TEXT[preview.context.instanceType ?? '']?.() ?? preview.context.instanceType ?? '', players: preview.context.players, friends: preview.context.friends })
							: m.view_settings_general_automation_rules_preview_no_instance()} ·
						{preview.context.gameRunning ? m.view_settings_general_automation_rules_preview_game_running() : m.view_settings_general_automation_rules_preview_game_not_running()}
					</span>
					{@render claim(m.view_settings_general_automation_rules_status(), e.status ? (STATUS_TEXT[e.status.value]?.label() ?? e.status.value) : undefined, e.status?.ruleName || e.status?.ruleId)}
					{@render claim(m.view_settings_general_automation_change_status_description(), e.statusDescription ? e.statusDescription.value || m.view_settings_general_automation_rules_preview_description_cleared() : undefined, e.statusDescription?.ruleName || e.statusDescription?.ruleId)}
					{@render claim(m.view_settings_general_automation_rules_invite_reply(), e.inviteAutoReply ? (e.inviteAutoReply.value ? m.view_settings_general_automation_rules_invite_reply_on() : m.view_settings_general_automation_rules_invite_reply_off()) : undefined, e.inviteAutoReply?.ruleName || e.inviteAutoReply?.ruleId)}
					<div class="flex justify-between gap-2">
						<span class="text-muted-foreground">{m.view_settings_general_automation_rules_preview_current()}</span>
						<span class="text-right">{STATUS_TEXT[preview.currentStatus]?.label() ?? preview.currentStatus}{preview.currentStatusDescription ? ` · ${preview.currentStatusDescription}` : ''}</span>
					</div>
					{#if preview.baselineStatus}
						<span class="text-xs text-muted-foreground">{m.view_settings_general_automation_rules_preview_baseline({ status: STATUS_TEXT[preview.baselineStatus]?.label() ?? preview.baselineStatus })}</span>
					{/if}
					{#if preview.overridden}<span class="text-xs text-muted-foreground">{m.view_settings_general_automation_rules_preview_overridden()}</span>{/if}
					{#if !preview.active}<span class="text-xs text-muted-foreground">{m.view_settings_general_automation_rules_preview_off()}</span>{/if}
				</div>
			{/if}

			<div class="flex items-center justify-end gap-2">
				{#if problem === 'tooManyRules'}
					<span class="text-xs text-destructive">{m.view_settings_general_automation_rules_problem_tooManyRules()}</span>
				{:else if dirty}
					<span class="text-xs text-muted-foreground">{m.view_settings_general_automation_rules_unsaved()}</span>
				{/if}
				<Button size="sm" disabled={!dirty || !!problem || saving} onclick={() => save()}>{m.view_settings_general_automation_rules_save()}</Button>
			</div>
		{/if}
	</div>
{/if}
