<script lang="ts">
	import { m } from '#lib/paraglide/messages.js';
	import * as Dialog from '#lib/components/ui/dialog/index.js';
	import { keyCaps, shortcutsIn, type ShortcutGroup } from '#lib/nav/shortcuts.js';
	import { isMac, keyboardShortcuts } from '#lib/nav/shortcuts.svelte.js';

	// The port's own dialog: the original binds its keys without listing them. It is also where the
	// page's one key listener sits. Every row comes from the table the listener acts on.
	const groups: { group: ShortcutGroup; title: string }[] = [
		{ group: 'general', get title() { return m.nav_shortcuts_group_general(); } },
		{ group: 'navigation', get title() { return m.nav_shortcuts_group_navigation(); } }
	];
	const mod = isMac ? '⌘' : 'Ctrl';
</script>

<svelte:window onkeydown={keyboardShortcuts.onKeydown} />

<Dialog.Root bind:open={keyboardShortcuts.open}>
	<Dialog.Content class="sm:max-w-2xl">
		<Dialog.Header>
			<Dialog.Title>{m.nav_shortcuts_header()}</Dialog.Title>
			<Dialog.Description>{keyboardShortcuts.enabled ? m.nav_shortcuts_description({ mod }) : m.nav_shortcuts_disabled()}</Dialog.Description>
		</Dialog.Header>
		<div class="flex max-h-[60vh] flex-col gap-4 overflow-y-auto pr-1" class:opacity-60={!keyboardShortcuts.enabled}>
			{#each groups as { group, title } (group)}
				<section>
					<h3 class="mb-1 text-xs font-medium text-muted-foreground uppercase">{title}</h3>
					<dl class="grid grid-cols-1 gap-x-8 sm:grid-cols-2">
						{#each shortcutsIn(group) as shortcut (shortcut.id)}
							<div class="flex min-h-8 items-center justify-between gap-3 border-b border-border/50 py-1">
								<dt class="min-w-0 truncate">{shortcut.label}</dt>
								<dd class="flex shrink-0 items-center gap-1">
									{#each shortcut.bindings as binding, bindingIndex (bindingIndex)}
										{#if bindingIndex > 0}<span class="px-0.5 text-xs text-muted-foreground">{m.nav_shortcuts_or()}</span>{/if}
										{#each binding as key, keyIndex (keyIndex)}
											{#if keyIndex > 0}<span class="px-0.5 text-xs text-muted-foreground">{m.nav_shortcuts_then()}</span>{/if}
											{#each keyCaps(key, isMac) as cap (cap)}
												<kbd class="pointer-events-none inline-flex h-5 min-w-5 items-center justify-center rounded-sm bg-muted px-1 font-sans text-xs font-medium text-muted-foreground">{cap}</kbd>
											{/each}
										{/each}
									{/each}
								</dd>
							</div>
						{/each}
					</dl>
				</section>
			{/each}
		</div>
		<p class="text-xs text-muted-foreground">{m.nav_shortcuts_browser_note({ mod })}</p>
	</Dialog.Content>
</Dialog.Root>
