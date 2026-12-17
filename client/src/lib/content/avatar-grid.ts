import type { OwnAvatar } from '#lib/api/types.js';

// The original's useAvatarCardGrid stretches full rows but keeps a small collection
// at the chosen card size. The row offsets only change on resize or a list change.
export function avatarLayout(items: Pick<OwnAvatar, 'tags'>[], width: number, scale: number, spacing: number) {
	const minWidth = Math.round(200 * scale);
	const gap = Math.round(12 * spacing);
	const capacity = Math.max(1, Math.floor((width + gap) / (minWidth + gap)));
	const columns = Math.max(1, Math.min(items.length, capacity));
	const cardWidth = items.length < capacity ? minWidth : Math.max(minWidth, (width - gap * (columns - 1)) / columns);

	// MyAvatarCard has a 5:2 thumbnail, a two-line name, padding and an optional tag strip.
	const base = Math.ceil((cardWidth - 2) * 0.4 + 2 + Math.max(9, Math.round(18 * scale)) * 2.75 + 2 * Math.round(6 * scale));
	const tags = 2 + Math.max(14, Math.round(22 * scale));
	const heights: number[] = [];
	const offsets: number[] = [];
	let height = 0;
	for (let i = 0; i < items.length; i += columns) {
		let row = base;
		for (let j = i; j < Math.min(i + columns, items.length); j++) {
			if (items[j].tags.length) {
				row += tags;
				break;
			}
		}
		if (i) height += gap;
		offsets.push(height);
		heights.push(row);
		height += row;
	}
	return { columns, cardWidth, gap, offsets, heights, height };
}

function rowAt(offsets: number[], position: number) {
	let low = 0;
	let high = offsets.length;
	while (low + 1 < high) {
		const mid = Math.floor((low + high) / 2);
		if (offsets[mid] <= position) low = mid;
		else high = mid;
	}
	return low;
}

// Keep five extra rows on either side as in the original's MyAvatars virtualizer.
export function avatarWindow(layout: ReturnType<typeof avatarLayout>, scrollTop: number, viewport: number) {
	const { offsets, columns, heights, height } = layout;
	const top = Math.max(0, Math.min(scrollTop, height - viewport));
	const first = Math.max(0, rowAt(offsets, top) - 5);
	const end = Math.min(offsets.length, rowAt(offsets, top + viewport) + 6);
	return { start: first * columns, end: end * columns, top: offsets[first] ?? 0, heights: heights.slice(first, end) };
}
