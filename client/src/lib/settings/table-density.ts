import { m } from '#lib/paraglide/messages.js';
import type { TableDensity } from '#lib/settings/appearance.svelte.js';

/**
 * The row heights offered in the nav menu and in Settings, tallest first. The original's labels:
 * standard spacing reads as Comfortable, the tighter one as Standard.
 */
export const tableDensityOptions: readonly { value: TableDensity; label: string }[] = [
	{ value: 'standard', get label() { return m.view_settings_appearance_appearance_table_density_comfortable(); } },
	{ value: 'comfortable', get label() { return m.view_settings_appearance_appearance_table_density_standard(); } },
	{ value: 'compact', get label() { return m.view_settings_appearance_appearance_table_density_compact(); } },
	{ value: 'dense', get label() { return m.view_settings_appearance_appearance_table_density_dense(); } }
];
