import type { OwnAvatar } from '#lib/api/types.js';

// Match the column ids and the empty rating returned by the original's MyAvatars columns.
export const avatarSortKeys = ['name', 'timeSpent', 'version', 'impostor', 'updated_at', 'created_at', 'visibility', 'pcPerf', 'androidPerf', 'iosPerf'] as const;
export type AvatarSortKey = typeof avatarSortKeys[number];

function value(item: OwnAvatar, key: AvatarSortKey): string | number {
	const { avatar } = item;
	switch (key) {
		case 'name': return avatar.name.toLowerCase();
		case 'timeSpent': return item.timeSpentMs;
		case 'version': return avatar.version ?? 0;
		case 'impostor': return avatar.impostorVersion ?? '';
		case 'visibility': return avatar.releaseStatus ?? '';
		case 'created_at': return avatar.createdAt ?? '';
		case 'updated_at': return avatar.updatedAt ?? '';
		case 'pcPerf': return avatar.performancePc ?? '';
		case 'androidPerf': return avatar.performanceAndroid ?? '';
		case 'iosPerf': return avatar.performanceIos ?? '';
	}
}

export function sortAvatars(items: OwnAvatar[], key: AvatarSortKey, descending: boolean) {
	const direction = descending ? -1 : 1;
	return [...items].sort((x, y) => {
		const a = value(x, key);
		const b = value(y, key);
		return (a < b ? -1 : a > b ? 1 : 0) * direction;
	});
}
