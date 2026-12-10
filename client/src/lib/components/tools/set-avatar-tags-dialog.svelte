<script lang="ts">
	import ArrowUpDown from '@lucide/svelte/icons/arrow-up-down';
	import { Latest } from '#lib/helpers/latest.js';
	import ExternalLink from '@lucide/svelte/icons/external-link';
	import ImageIcon from '@lucide/svelte/icons/image';
	import { untrack } from 'svelte';
	import { toast } from 'svelte-sonner';
	import { m } from '#lib/paraglide/messages.js';
	import { api, ApiError } from '#lib/api/client.js';
	import { imageSrc } from '#lib/api/links.js';
	import type { OwnAvatar } from '#lib/api/types.js';
	import { ownPath, vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';
	import DataTableEmpty from '#lib/components/common/data-table-empty.svelte';
	import PersonAvatar from '#lib/components/common/person-avatar.svelte';
	import { Badge } from '#lib/components/ui/badge/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import { Checkbox } from '#lib/components/ui/checkbox/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import { Input } from '#lib/components/ui/input/index.js';
	import * as Select from '#lib/components/ui/select/index.js';
	import { Separator } from '#lib/components/ui/separator/index.js';
	import { Spinner } from '#lib/components/ui/spinner/index.js';
	import {
		allVisibleSelected,
		availableTags,
		CONTENT_TAGS,
		contentTagsOf,
		pendingAvatars,
		saveAvatarTags,
		saveMessages,
		splitContentTags,
		tagLabel,
		targetContentTags,
		toggleSelection,
		toggleSelectVisible,
		visibleAvatars,
		type ReleaseStatusFilter,
		type SortBy,
		type TaggedAvatar
	} from '#lib/content/set-avatar-tags.js';
	import { toastError } from '#lib/helpers/feedback.js';
	import { userDialog } from '#lib/people/user-dialog.svelte.js';

	// The original's SetAvatarTagsDialog, which Tools hosts: the content warning tags of your own
	// avatars, replaced on every selected one together. What it decides is in set-avatar-tags.ts.
	let {
		open,
		avatarId = '',
		tags = [],
		onclose
	}: {
		open: boolean;
		/** The avatar the dialog opens with selected, when the avatar pop-up opened it. */
		avatarId?: string;
		/** That avatar's tags, which fill the checkboxes and the custom tags. */
		tags?: string[];
		onclose: () => void;
	} = $props();

	let ownAvatars = $state<TaggedAvatar[]>([]);
	let selectedAvatarIds = $state(new Set<string>());
	let selectedContentTags = $state<string[]>([]);
	let customTagsInput = $state('');
	let searchQuery = $state('');
	let releaseStatusFilter = $state<ReleaseStatusFilter>('all');
	let tagFilter = $state('all');
	let sortBy = $state<SortBy>('name');
	let loading = $state(false);
	let saving = $state(false);
	let saveProgress = $state(0);
	let saveTotal = $state(0);

	const statusLabels: Record<ReleaseStatusFilter, () => string> = {
		all: m.dialog_set_avatar_tags_filter_all_status,
		public: m.dialog_set_avatar_tags_filter_public,
		private: m.dialog_set_avatar_tags_filter_private
	};
	const sortLabels: Record<SortBy, () => string> = {
		name: m.dialog_set_avatar_tags_sort_by_name,
		update: m.dialog_set_avatar_tags_sort_by_update,
		createdAt: m.dialog_set_avatar_tags_sort_by_uploaded
	};
	const tagFilterLabel = (value: string) =>
		value === 'all' ? m.dialog_set_avatar_tags_filter_all_tags() : value === 'untagged' ? m.dialog_set_avatar_tags_filter_untagged() : value === 'tagged' ? m.dialog_set_avatar_tags_filter_tagged() : tagLabel(value);

	const target = $derived(targetContentTags(selectedContentTags, customTagsInput));
	const tagOptions = $derived(availableTags(ownAvatars));
	const visible = $derived(visibleAvatars(ownAvatars, { query: searchQuery, releaseStatus: releaseStatusFilter, tag: tagFilter, sortBy }));
	const allSelected = $derived(allVisibleSelected(visible, selectedAvatarIds));
	const pending = $derived(pendingAvatars(ownAvatars, selectedAvatarIds, target));

	$effect(() => {
		if (open) untrack(initDialog);
	});

	function initDialog() {
		ownAvatars = [];
		selectedAvatarIds = new Set(avatarId ? [avatarId] : []);
		searchQuery = '';
		releaseStatusFilter = 'all';
		tagFilter = 'all';
		saveProgress = 0;
		const split = splitContentTags({ tags });
		selectedContentTags = split.checked;
		customTagsInput = split.custom;
		fetchOwnAvatars();
	}

	const fetchToken = new Latest();

	// The original shows the own avatars it has cached and pages through GET avatars?user=me on
	// every opening. Here the server answers with the ones it stored, and asks VRChat for them
	// only when its copy is older than ten minutes (upstream issues 1611 and 1758); every save
	// stores what VRChat answered, so the stored tags are the current ones.
	async function fetchOwnAvatars() {
		if (!vrchatAuth.ownerUserId) return;
		const current = fetchToken.start();
		loading = true;
		try {
			const own = await api.get<OwnAvatar[]>(ownPath('/avatars'));
			if (!current()) return;
			ownAvatars = own.map(({ avatar }) => ({
				id: avatar.id,
				name: avatar.name,
				thumbnailImageUrl: avatar.thumbnailImageUrl,
				releaseStatus: avatar.releaseStatus,
				tags: avatar.tags ?? [],
				createdAt: avatar.createdAt,
				updatedAt: avatar.updatedAt
			}));
		} catch (err) {
			if (current()) toastError(err);
		} finally {
			if (current()) loading = false;
		}
	}

	function deselectAvatar(id: string) {
		const ids = new Set(selectedAvatarIds);
		ids.delete(id);
		selectedAvatarIds = ids;
	}

	function toggleContentTag(tag: string, checked: boolean) {
		const next = selectedContentTags.filter((selected) => selected !== tag);
		if (checked) next.push(tag);
		selectedContentTags = next;
	}

	async function save() {
		if (saving) return;
		const avatars = pending.slice();
		saving = true;
		saveProgress = 0;
		saveTotal = avatars.length;
		try {
			const outcome = await saveAvatarTags(avatars, target, {
				save: (avatar, tags) => api.put(ownPath(`/avatars/${encodeURIComponent(avatar.id)}`), { tags }),
				isDeleted: (err) => ApiError.from(err).status === 404,
				isOpen: () => open,
				// The original applies the avatar VRChat answers with; the server has stored that one,
				// and its content tags are the ones just sent.
				onSaved: (avatar, tags) => {
					ownAvatars = ownAvatars.map((own) => (own.id === avatar.id ? { ...own, tags } : own));
					deselectAvatar(avatar.id);
					saveProgress++;
				},
				// The original's removeDeletedAvatar. Its cache is the server's stored avatars here,
				// and the server has hidden this one already.
				onDeleted: (avatar) => {
					console.warn('Skipping deleted avatar', avatar.id);
					ownAvatars = ownAvatars.filter((own) => own.id !== avatar.id);
					deselectAvatar(avatar.id);
					saveProgress++;
				}
			});
			if (outcome.kind === 'paused') console.error(outcome.error);
			const messages = saveMessages(outcome);
			if (messages.warning) toast.warning(messages.warning);
			if (messages.success) toast.success(messages.success);
			if (messages.error) toast.error(messages.error);
		} finally {
			saving = false;
		}
	}
</script>

<Dialog.Root {open} onOpenChange={(value) => !value && onclose()}>
	<Dialog.Content class="flex h-[85vh] flex-col gap-4 overflow-hidden sm:max-w-195">
		<Dialog.Header class="shrink-0">
			<Dialog.Title>{m.dialog_set_avatar_tags_header()}</Dialog.Title>
		</Dialog.Header>

		{#if open}
			<div class="flex min-h-0 flex-1 flex-col">
				<div class="flex shrink-0 flex-col gap-2">
					<span class="text-sm font-medium">{m.dialog_set_avatar_tags_content_tags()}</span>
					<div class="flex flex-wrap gap-x-4 gap-y-2">
						{#each CONTENT_TAGS as tag (tag)}
							<label class="inline-flex cursor-pointer items-center gap-2 text-sm">
								<Checkbox checked={selectedContentTags.includes(tag)} onCheckedChange={(value) => toggleContentTag(tag, value === true)} />
								<span>{tagLabel(tag)}</span>
							</label>
						{/each}
					</div>
					<Input bind:value={customTagsInput} placeholder={m.dialog_set_avatar_tags_custom_tags_placeholder()} />
				</div>

				<Separator class="my-3 shrink-0" />

				<div class="flex shrink-0 flex-wrap items-center gap-2">
					<Input bind:value={searchQuery} class="h-8 min-w-40 flex-1" placeholder={m.dialog_set_avatar_tags_search_placeholder()} />
					<Select.Root type="single" bind:value={releaseStatusFilter}>
						<Select.Trigger size="sm">{statusLabels[releaseStatusFilter]()}</Select.Trigger>
						<Select.Content>
							<Select.Item value="all">{m.dialog_set_avatar_tags_filter_all_status()}</Select.Item>
							<Select.Item value="public">{m.dialog_set_avatar_tags_filter_public()}</Select.Item>
							<Select.Item value="private">{m.dialog_set_avatar_tags_filter_private()}</Select.Item>
						</Select.Content>
					</Select.Root>
					<Select.Root type="single" bind:value={tagFilter}>
						<Select.Trigger size="sm">{tagFilterLabel(tagFilter)}</Select.Trigger>
						<Select.Content>
							<Select.Item value="all">{m.dialog_set_avatar_tags_filter_all_tags()}</Select.Item>
							<Select.Item value="untagged">{m.dialog_set_avatar_tags_filter_untagged()}</Select.Item>
							<Select.Item value="tagged">{m.dialog_set_avatar_tags_filter_tagged()}</Select.Item>
							{#each tagOptions as tag (tag)}
								<Select.Item value={tag}>{tagLabel(tag)}</Select.Item>
							{/each}
						</Select.Content>
					</Select.Root>
					<Select.Root type="single" bind:value={sortBy}>
						<Select.Trigger size="sm">
							<ArrowUpDown class="text-muted-foreground" />
							<span class="text-muted-foreground">{m.dialog_set_avatar_tags_sort_by()}</span>
							{sortLabels[sortBy]()}
						</Select.Trigger>
						<Select.Content>
							<Select.Item value="name">{m.dialog_set_avatar_tags_sort_by_name()}</Select.Item>
							<Select.Item value="update">{m.dialog_set_avatar_tags_sort_by_update()}</Select.Item>
							<Select.Item value="createdAt">{m.dialog_set_avatar_tags_sort_by_uploaded()}</Select.Item>
						</Select.Content>
					</Select.Root>
				</div>

				<div class="mt-2 flex shrink-0 items-center gap-2 text-sm">
					<Button size="sm" variant="outline" disabled={!visible.length} onclick={() => (selectedAvatarIds = toggleSelectVisible(visible, selectedAvatarIds))}>
						{allSelected ? m.dialog_set_avatar_tags_select_none() : m.dialog_set_avatar_tags_select_all()}
					</Button>
					<span class="text-muted-foreground">{m.dialog_set_avatar_tags_selected_count({ selected: selectedAvatarIds.size, total: ownAvatars.length })}</span>
					{#if saving}
						<Spinner class="ml-auto" />
						<span>{saveProgress} / {saveTotal}</span>
					{:else if loading}
						<Spinner class="ml-auto" />
					{/if}
				</div>

				<div class="mt-2 grid min-h-0 flex-1 grid-cols-2 content-start gap-1 overflow-y-auto">
					{#each visible as avatar (avatar.id)}
						{@const selected = selectedAvatarIds.has(avatar.id)}
						{@const contentTags = contentTagsOf(avatar)}
						<div
							role="button"
							tabindex="0"
							class="flex cursor-pointer items-center gap-2.5 rounded-md p-1.5 text-[13px] hover:bg-accent/50 {selected ? 'bg-accent' : ''}"
							onclick={() => (selectedAvatarIds = toggleSelection(selectedAvatarIds, avatar.id))}
							onkeydown={(e) => e.key === 'Enter' && e.target === e.currentTarget && (selectedAvatarIds = toggleSelection(selectedAvatarIds, avatar.id))}
						>
							<Checkbox checked={selected} class="pointer-events-none" tabindex={-1} />
							<PersonAvatar src={imageSrc(avatar.thumbnailImageUrl)} fallback={ImageIcon} class="mr-0" />
							<div class="flex-1 overflow-hidden">
								<span class="block truncate leading-4.5 font-medium">{avatar.name}</span>
								<span class="block truncate text-xs text-muted-foreground">{avatar.releaseStatus}</span>
								{#if contentTags.length}
									<div class="mt-0.5 flex flex-wrap gap-1">
										{#each contentTags as tag (tag)}
											<Badge variant="secondary" class="px-1.5 py-0 text-[11px]">{tagLabel(tag)}</Badge>
										{/each}
									</div>
								{/if}
							</div>
							<Button
								size="icon-sm"
								variant="ghost"
								class="rounded-full"
								aria-label={avatar.name}
								onclick={(e: MouseEvent) => {
									e.stopPropagation();
									userDialog.openAvatar(avatar.id);
								}}
							>
								<ExternalLink />
							</Button>
						</div>
					{/each}
					{#if !visible.length && !loading}
						<div class="col-span-2 flex items-center justify-center">
							<DataTableEmpty type={ownAvatars.length ? 'nomatch' : 'nodata'} />
						</div>
					{/if}
				</div>
			</div>
		{/if}

		<Dialog.Footer class="shrink-0">
			<Button variant="secondary" class="mr-2" onclick={onclose}>{m.dialog_set_avatar_tags_cancel()}</Button>
			<Button disabled={saving || !pending.length} onclick={save}>{m.dialog_set_avatar_tags_save_count({ count: pending.length })}</Button>
		</Dialog.Footer>
	</Dialog.Content>
</Dialog.Root>
