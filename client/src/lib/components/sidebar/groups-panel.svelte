<script lang="ts">
	import { PERSON_NAME } from '#lib/details.js';
	import PersonAvatar from '#lib/components/common/person-avatar.svelte';
	import { m } from '#lib/paraglide/messages.js';
	import BackToTop from '#lib/components/common/back-to-top.svelte';
	import { goto } from '$app/navigation';
	import Users from '@lucide/svelte/icons/users';
	import Location from '#lib/components/instance/location.svelte';
	import * as ContextMenu from '#lib/components/ui/context-menu/index.js';
	import { groupHref, iconSrc } from '#lib/api/links.js';
	import { canInviteSelf } from '#lib/instances/instance-launch.svelte.js';
	import { PanelNotice } from '#lib/people/panel-notice.svelte.js';
	import PanelNoticeBox from './panel-notice.svelte';
	import SelfInviteItems from './self-invite-items.svelte';
	import SidebarSectionHeader from './sidebar-section-header.svelte';
	import { sidebarData, type GroupInstance } from '#lib/people/sidebar-data.svelte.js';
	import { appearance } from '#lib/settings/appearance.svelte.js';
	import { vrchatAuth } from '#lib/api/vrchat-auth.svelte.js';

	// The original's GroupsSidebar: open instances grouped by group, each group folding.
	const ageGatedVisible = $derived(appearance.isAgeGatedInstancesVisible.value);
	let collapsed = $state<string[]>([]);
	const notice = new PanelNotice();

	const byGroup = $derived.by(() => {
		const groups = new Map<string, GroupInstance[]>();
		for (const instance of sidebarData.groupInstances) {
			const list = groups.get(instance.groupId);
			if (list) list.push(instance);
			else groups.set(instance.groupId, [instance]);
		}
		return [...groups.values()];
	});

	// The original's BackToTop for this list.
	let scroller = $state<HTMLElement | undefined>();
</script>

<div class="relative h-full">
	<div bind:this={scroller} class="h-full w-full overflow-auto">
		<div class="px-1.5 py-2.5">
			{#each byGroup as group, index (group[0].groupId)}
				{@const groupId = group[0].groupId}
				{@const isCollapsed = collapsed.includes(groupId)}
				<SidebarSectionHeader
					label={group[0].groupName}
					count={group.length}
					dash
					expanded={!isCollapsed}
					style="padding-top: {index === 0 ? '0px' : '10px'}"
					onclick={() => (collapsed = isCollapsed ? collapsed.filter((id) => id !== groupId) : [...collapsed, groupId])}
				/>
				{#if !isCollapsed}
					{#each group as row (row.location)}
						<ContextMenu.Root>
							<ContextMenu.Trigger>
								{#snippet child({ props })}
									<div {...props} class="box-border flex cursor-pointer items-center p-1.5 text-compact hover:rounded-lg hover:bg-muted/50" role="button" tabindex="0" onclick={() => goto(groupHref(row.groupId))} onkeydown={(e) => e.key === 'Enter' && goto(groupHref(row.groupId))}>
										{#if ageGatedVisible || !row.ageGate}
											<PersonAvatar src={iconSrc(row.groupIconUrl)} fallback={Users} />
											<div class="flex-1 overflow-hidden">
												<span class={PERSON_NAME}>
													<span>{row.groupName}</span>
													<span class="ml-1.5 font-normal">({row.userCount}/{row.capacity})</span>
												</span>
												<Location class="text-xs" location={row.location} link={false} />
											</div>
										{/if}
									</div>
								{/snippet}
							</ContextMenu.Trigger>
							<ContextMenu.Content>
								<SelfInviteItems location={row.location} disabled={!canInviteSelf(row.location, vrchatAuth.ownerUserId)} {notice} />
							</ContextMenu.Content>
						</ContextMenu.Root>
					{/each}
				{/if}
			{/each}
		</div>
	</div>
	<PanelNoticeBox {notice} />
</div>

<BackToTop target={scroller} />
