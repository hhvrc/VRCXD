<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import * as ContextMenu from '#lib/components/ui/context-menu/index.js';
	import { instanceDialogs, selfInvite } from '#lib/instances/instance-launch.svelte.js';
	import type { PanelNotice } from '#lib/people/panel-notice.svelte.js';

	// The Launch and Self invite items of a sidebar row's context menu, as the original's
	// FriendsSidebar and GroupsSidebar both have them; disabled where you cannot invite yourself.
	let { location, disabled, notice }: { location: string; disabled: boolean; notice: PanelNotice } = $props();
</script>

<ContextMenu.Item {disabled} onSelect={() => (instanceDialogs.launch = { location })}>{m.dialog_user_info_launch_invite_tooltip()}</ContextMenu.Item>
<ContextMenu.Item {disabled} onSelect={() => notice.act(() => selfInvite(location), m.message_invite_self_sent())}>{m.dialog_user_info_self_invite_tooltip()}</ContextMenu.Item>
