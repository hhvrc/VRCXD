import { describe, expect, test } from 'vitest';
import { MOBILE_LIMITS, PC_LIMITS, type RankedStat } from '../content/avatar-performance-limits.js';
import { avatarPerformanceRows, formatStat, limitsFor, rankLabel, rankOf, RANKS, statLabel } from '../content/avatar-performance.js';
import type { FileAnalysis } from '../content/file-analysis.js';

const MB = 1024 * 1024;

// The shape of VRChat's file analysis of an avatar bundle (GET /analysis/{fileId}/{version}/{variant}).
const analysis = (avatarStats: Record<string, unknown>, extra: Partial<FileAnalysis> = {}) => ({ success: true, fileSize: 12 * MB, uncompressedSize: 60 * MB, avatarStats, ...extra }) as FileAnalysis;
const rowOf = (stats: Record<string, unknown>, platform: string, stat: string) => avatarPerformanceRows(analysis(stats), platform).find((row) => row.stat === stat);

describe('avatar performance limits', () => {
	test('each table rises from Excellent to Poor, so a rank is the first limit a value is within', () => {
		for (const table of [PC_LIMITS, MOBILE_LIMITS]) {
			for (const [stat, limits] of Object.entries(table)) {
				expect(limits, stat).toHaveLength(4);
				expect([...limits].sort((a, b) => a - b), stat).toEqual([...limits]);
			}
		}
	});

	test('mobile is never looser than PC, and ranks nothing PC does not', () => {
		for (const [stat, limits] of Object.entries(MOBILE_LIMITS)) {
			const pc = PC_LIMITS[stat as RankedStat];
			expect(pc, stat).toBeDefined();
			limits.forEach((limit, index) => expect(limit, `${stat} ${RANKS[index]}`).toBeLessThanOrEqual(pc[index]));
		}
	});

	test('the components VRChat removes on mobile have no mobile limit', () => {
		for (const stat of ['lightCount', 'clothCount', 'totalClothVertices', 'physicsColliders', 'physicsRigidbodies', 'audioSourceCount'] as const) {
			expect(PC_LIMITS[stat]).toBeDefined();
			expect(MOBILE_LIMITS[stat]).toBeUndefined();
		}
	});

	test('Android and iOS share the mobile table, PC has its own, and other platforms have none', () => {
		expect(limitsFor('standalonewindows')).toBe(PC_LIMITS);
		expect(limitsFor('android')).toBe(MOBILE_LIMITS);
		expect(limitsFor('ios')).toBe(MOBILE_LIMITS);
		expect(limitsFor('linux')).toBeUndefined();
	});
});

describe('rankOf', () => {
	test('a value on a limit keeps that rank and one above it drops to the next', () => {
		const limits = PC_LIMITS.totalPolygons;
		expect(rankOf(0, limits)).toBe('Excellent');
		expect(rankOf(32_000, limits)).toBe('Excellent');
		expect(rankOf(32_001, limits)).toBe('Good');
		// Good, Medium and Poor share 70,000 triangles on PC, so there the best of them is the rank.
		expect(rankOf(70_000, limits)).toBe('Good');
		expect(rankOf(70_001, limits)).toBe('VeryPoor');
	});

	test('every rank is reachable where the limits differ', () => {
		const limits = PC_LIMITS.boneCount;
		expect([75, 150, 256, 400, 401].map((value) => rankOf(value, limits))).toEqual([...RANKS]);
	});

	test('a zero limit ranks zero Excellent and anything more by the first limit that allows it', () => {
		expect(rankOf(0, PC_LIMITS.lightCount)).toBe('Excellent');
		expect(rankOf(1, PC_LIMITS.lightCount)).toBe('Poor');
		expect(rankOf(2, PC_LIMITS.lightCount)).toBe('VeryPoor');
	});
});

describe('avatarPerformanceRows', () => {
	test('a stat is ranked by the table of the bundle\'s platform', () => {
		const stats = { totalPolygons: 18_000, boneCount: 120, physBoneComponentCount: 4 };
		expect(rowOf(stats, 'standalonewindows', 'totalPolygons')).toEqual({ stat: 'totalPolygons', kind: 'count', value: 18_000, limits: PC_LIMITS.totalPolygons, rank: 'Excellent' });
		expect(rowOf(stats, 'android', 'totalPolygons')?.rank).toBe('Poor');
		expect(rowOf(stats, 'ios', 'totalPolygons')?.rank).toBe('Poor');
		expect(rowOf(stats, 'standalonewindows', 'boneCount')?.rank).toBe('Good');
		expect(rowOf(stats, 'android', 'boneCount')?.rank).toBe('Medium');
		expect(rowOf(stats, 'standalonewindows', 'physBoneComponentCount')?.rank).toBe('Excellent');
		expect(rowOf(stats, 'android', 'physBoneComponentCount')?.rank).toBe('Good');
	});

	test('texture memory is compared in bytes', () => {
		expect(rowOf({ totalTextureUsage: 40 * MB }, 'standalonewindows', 'totalTextureUsage')).toMatchObject({ kind: 'bytes', rank: 'Excellent' });
		expect(rowOf({ totalTextureUsage: 40 * MB + 1 }, 'standalonewindows', 'totalTextureUsage')?.rank).toBe('Good');
		expect(rowOf({ totalTextureUsage: 40 * MB + 1 }, 'android', 'totalTextureUsage')?.rank).toBe('VeryPoor');
	});

	test('particle trails and collision are flags, allowed from Medium on PC and only at Poor on mobile', () => {
		const on = { particleTrailsEnabled: true, particleCollisionEnabled: false };
		expect(rowOf(on, 'standalonewindows', 'particleTrailsEnabled')).toMatchObject({ kind: 'flag', value: 1, rank: 'Medium' });
		expect(rowOf(on, 'android', 'particleTrailsEnabled')?.rank).toBe('Poor');
		expect(rowOf(on, 'standalonewindows', 'particleCollisionEnabled')).toMatchObject({ value: 0, rank: 'Excellent' });
	});

	test('a stat the platform has no limit for is listed without a rank', () => {
		const stats = { lightCount: 2, audioSourceCount: 3, materialCount: 9 };
		expect(rowOf(stats, 'standalonewindows', 'lightCount')?.rank).toBe('VeryPoor');
		expect(rowOf(stats, 'android', 'lightCount')).toEqual({ stat: 'lightCount', kind: 'count', value: 2 });
		expect(rowOf(stats, 'android', 'audioSourceCount')).toEqual({ stat: 'audioSourceCount', kind: 'count', value: 3 });
		expect(rowOf(stats, 'standalonewindows', 'materialCount')).toEqual({ stat: 'materialCount', kind: 'count', value: 9 });
		expect(avatarPerformanceRows(analysis({ totalPolygons: 1 }), 'linux').every((row) => row.rank === undefined)).toBe(true);
	});

	test('the bundle\'s sizes follow the stats, unranked', () => {
		const rows = avatarPerformanceRows(analysis({ totalPolygons: 1 }), 'standalonewindows');
		expect(rows.map((row) => row.stat)).toEqual(['totalPolygons', 'fileSize', 'uncompressedSize']);
		expect(rows[1]).toEqual({ stat: 'fileSize', kind: 'bytes', value: 12 * MB });
		expect(rows[2]).toEqual({ stat: 'uncompressedSize', kind: 'bytes', value: 60 * MB });
	});

	test('only what VRChat reported is listed, in the order of its tables', () => {
		const rows = avatarPerformanceRows(analysis({ boneCount: 10, skinnedMeshCount: 1, totalPolygons: 5, lipSync: 3, bounds: [1, 2, 1], contactCount: null, animatorCount: '2', particleTrailsEnabled: 1 }, { fileSize: undefined, uncompressedSize: undefined }), 'standalonewindows');
		expect(rows.map((row) => row.stat)).toEqual(['totalPolygons', 'skinnedMeshCount', 'boneCount']);
	});

	test('an analysis without avatar stats gives no rows', () => {
		expect(avatarPerformanceRows(undefined, 'standalonewindows')).toEqual([]);
		expect(avatarPerformanceRows({ fileSize: 5 * MB, uncompressedSize: 9 * MB }, 'standalonewindows')).toEqual([]);
	});

	test('a full analysis ranks every stat of the PC table and names each row', () => {
		const stats = Object.fromEntries(Object.keys(PC_LIMITS).map((stat) => [stat, stat.endsWith('Enabled') ? false : 0]));
		const rows = avatarPerformanceRows(analysis(stats), 'standalonewindows');
		expect(rows.filter((row) => row.rank).map((row) => row.stat).sort()).toEqual(Object.keys(PC_LIMITS).sort());
		expect(rows.every((row) => row.rank === undefined || row.rank === 'Excellent')).toBe(true);
		for (const row of rows) expect(statLabel(row.stat), row.stat).not.toBe(row.stat);
	});
});

describe('avatar performance text', () => {
	test('counts are grouped, sizes are file sizes and flags read yes or no', () => {
		expect(formatStat('count', 70000)).toBe('70,000');
		expect(formatStat('bytes', 40 * MB)).toBe('40.00 MB');
		expect(formatStat('flag', 1)).toBe('Yes');
		expect(formatStat('flag', 0)).toBe('No');
	});

	test('stats and ranks use the names of VRChat\'s tables and the original\'s rating names', () => {
		expect(statLabel('totalPolygons')).toBe('Triangles');
		expect(statLabel('physBoneCollisionCheckCount')).toBe('PhysBones Collision Check Count');
		expect(RANKS.map(rankLabel)).toEqual(['Excellent', 'Good', 'Medium', 'Poor', 'Very Poor']);
	});
});
