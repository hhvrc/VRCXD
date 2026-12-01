<script lang="ts">
	import { EMPTY_STATE } from '#lib/styles.js';
	import { m } from '#lib/paraglide/messages.js';
	import { imageSrc } from '#lib/api/links.js';
	import UserPlus from '@lucide/svelte/icons/user-plus';
	import Users from '@lucide/svelte/icons/users';
	import { untrack } from 'svelte';
	import ClearableInput from '#lib/components/group-moderation/clearable-input.svelte';
	import * as Avatar from '#lib/components/ui/avatar/index.js';
	import { Button } from '#lib/components/ui/button/index.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import * as Tooltip from '#lib/components/ui/tooltip/index.js';
	import ToolRefreshButton from './tool-refresh-button.svelte';
	import { showGroupMemberModeration } from '#lib/groups/group-moderation.svelte.js';
	import { groupModerationTool as tool } from '#lib/groups/group-moderation-tool.svelte.js';

	// The original's GroupModerationDialog: the groups the account can moderate with a search box,
	// each opening its moderation tool, and a count of pending join requests that opens the tool on
	// Invites > Join. The moderation tool is the main pop-up here, so this dialog closes to show it.

	let { open = $bindable(false) }: { open?: boolean } = $props();

	$effect(() => {
		if (!open) return;
		untrack(() => tool.open());
		return () => tool.close();
	});

	function moderate(groupId: string, inviteTab = '') {
		open = false;
		showGroupMemberModeration(groupId, '', inviteTab);
	}
</script>

<Dialog.Root bind:open>
	<Dialog.Content class="sm:max-w-2xl">
		<Dialog.Header>
			<Dialog.Title>{m.dialog_group_moderation_header()}</Dialog.Title>
		</Dialog.Header>
		<div class="flex items-center gap-2">
			<ClearableInput bind:value={tool.search} class="flex-1" placeholder={m.dialog_group_moderation_search_placeholder()} />
			<ToolRefreshButton label={m.dialog_group_actions_refresh()} loading={tool.loading} onclick={() => tool.loadCounts()} />
		</div>
		<Tooltip.Provider>
			<div class="max-h-[60vh] overflow-y-auto">
				{#if !tool.filtered.length && !tool.loading}<p class="{EMPTY_STATE} text-xs">{m.common_no_data()}</p>{/if}
				{#each tool.filtered as group (group.id)}
					<div class="flex items-center gap-3 border-b py-2 last:border-b-0">
						<Avatar.Root class="size-9 flex-none">
							<Avatar.Image src={imageSrc(group.iconUrl) ?? undefined} class="object-cover" />
							<Avatar.Fallback><Users class="size-4 text-muted-foreground" /></Avatar.Fallback>
						</Avatar.Root>
						<button type="button" class="min-w-0 flex-1 cursor-pointer truncate text-left text-sm font-medium hover:underline" onclick={() => moderate(group.id)}>{group.name}</button>
						{#if group.id in tool.counts}
							<Tooltip.Root>
								<Tooltip.Trigger>
									{#snippet child({ props })}
										<Button {...props} size="sm" variant="ghost" data-testid="join-request-count" onclick={() => moderate(group.id, 'join')}>
											<UserPlus class="size-4" />
											{tool.counts[group.id]}
										</Button>
									{/snippet}
								</Tooltip.Trigger>
								<Tooltip.Content side="top">{m.dialog_group_member_moderation_join_requests()}</Tooltip.Content>
							</Tooltip.Root>
						{/if}
					</div>
				{/each}
			</div>
		</Tooltip.Provider>
	</Dialog.Content>
</Dialog.Root>
