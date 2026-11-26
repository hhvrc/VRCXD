import { m } from '#lib/paraglide/messages.js';
import { formatFileSize } from '#lib/helpers/format.js';
import { MOBILE_LIMITS, PC_LIMITS, type RankLimits, type RankedStat } from '#lib/content/avatar-performance-limits.js';
import type { FileAnalysis } from '#lib/content/file-analysis.js';

// What the avatar page shows of VRChat's file analysis beyond the original, which only prints it as
// JSON: each stat of `avatarStats` beside the limits of VRChat's Avatar Performance Ranking System
// for the bundle's platform, and the rank the stat alone would give the avatar.

/** VRChat's own spelling of the ranks, as in a package's `performanceRating`, best first. */
export const RANKS = ['Excellent', 'Good', 'Medium', 'Poor', 'VeryPoor'] as const;
export type PerformanceRank = (typeof RANKS)[number];

/** A number, a size in bytes, or something that is on or off. */
export type StatKind = 'count' | 'bytes' | 'flag';
/** Stats VRChat reports but does not rank an avatar by; the two sizes are the bundle's, not `avatarStats`'. */
type UnrankedStat = 'materialCount' | 'blendShapeCount' | 'cameraCount' | 'fileSize' | 'uncompressedSize';
export type AvatarStat = RankedStat | UnrankedStat;

export type AvatarStatRow = {
	stat: AvatarStat;
	kind: StatKind;
	/** A flag is 1 when on, so it compares with its limits like any count. */
	value: number;
	/** Absent when VRChat does not rank this stat on the platform. */
	limits?: RankLimits;
	rank?: PerformanceRank;
};

// In the order of VRChat's tables, with the stats it does not rank after the ones they belong beside.
const STATS: readonly { stat: AvatarStat; kind: StatKind; label: () => string }[] = [
	{ stat: 'totalPolygons', kind: 'count', label: m.dialog_avatar_performance_triangles },
	{ stat: 'totalTextureUsage', kind: 'bytes', label: m.dialog_avatar_performance_texture_memory },
	{ stat: 'skinnedMeshCount', kind: 'count', label: m.dialog_avatar_performance_skinned_meshes },
	{ stat: 'meshCount', kind: 'count', label: m.dialog_avatar_performance_basic_meshes },
	{ stat: 'materialSlotsUsed', kind: 'count', label: m.dialog_avatar_performance_material_slots },
	{ stat: 'materialCount', kind: 'count', label: m.dialog_avatar_performance_materials },
	{ stat: 'physBoneComponentCount', kind: 'count', label: m.dialog_avatar_performance_physbone_components },
	{ stat: 'physBoneTransformCount', kind: 'count', label: m.dialog_avatar_performance_physbone_transforms },
	{ stat: 'physBoneColliderCount', kind: 'count', label: m.dialog_avatar_performance_physbone_colliders },
	{ stat: 'physBoneCollisionCheckCount', kind: 'count', label: m.dialog_avatar_performance_physbone_collision_checks },
	{ stat: 'contactCount', kind: 'count', label: m.dialog_avatar_performance_contacts },
	{ stat: 'constraintCount', kind: 'count', label: m.dialog_avatar_performance_constraints },
	{ stat: 'constraintDepth', kind: 'count', label: m.dialog_avatar_performance_constraint_depth },
	{ stat: 'animatorCount', kind: 'count', label: m.dialog_avatar_performance_animators },
	{ stat: 'boneCount', kind: 'count', label: m.dialog_avatar_performance_bones },
	{ stat: 'blendShapeCount', kind: 'count', label: m.dialog_avatar_performance_blend_shapes },
	{ stat: 'lightCount', kind: 'count', label: m.dialog_avatar_performance_lights },
	{ stat: 'particleSystemCount', kind: 'count', label: m.dialog_avatar_performance_particle_systems },
	{ stat: 'totalMaxParticles', kind: 'count', label: m.dialog_avatar_performance_total_particles },
	{ stat: 'meshParticleMaxPolygons', kind: 'count', label: m.dialog_avatar_performance_mesh_particle_polygons },
	{ stat: 'particleTrailsEnabled', kind: 'flag', label: m.dialog_avatar_performance_particle_trails },
	{ stat: 'particleCollisionEnabled', kind: 'flag', label: m.dialog_avatar_performance_particle_collision },
	{ stat: 'trailRendererCount', kind: 'count', label: m.dialog_avatar_performance_trail_renderers },
	{ stat: 'lineRendererCount', kind: 'count', label: m.dialog_avatar_performance_line_renderers },
	{ stat: 'clothCount', kind: 'count', label: m.dialog_avatar_performance_cloths },
	{ stat: 'totalClothVertices', kind: 'count', label: m.dialog_avatar_performance_cloth_vertices },
	{ stat: 'physicsColliders', kind: 'count', label: m.dialog_avatar_performance_physics_colliders },
	{ stat: 'physicsRigidbodies', kind: 'count', label: m.dialog_avatar_performance_physics_rigidbodies },
	{ stat: 'audioSourceCount', kind: 'count', label: m.dialog_avatar_performance_audio_sources },
	{ stat: 'cameraCount', kind: 'count', label: m.dialog_avatar_performance_cameras },
	{ stat: 'fileSize', kind: 'bytes', label: m.dialog_avatar_performance_download_size },
	{ stat: 'uncompressedSize', kind: 'bytes', label: m.dialog_avatar_performance_uncompressed_size }
];

/** The table a platform's bundle is ranked by: VRChat's platform names, as the keys of the file analysis. */
export function limitsFor(platform: string): Partial<Record<RankedStat, RankLimits>> | undefined {
	if (platform === 'standalonewindows') return PC_LIMITS;
	if (platform === 'android' || platform === 'ios') return MOBILE_LIMITS;
	return undefined;
}

/** The best rank whose limit the value is within; above them all is Very Poor. */
export function rankOf(value: number, limits: RankLimits): PerformanceRank {
	const index = limits.findIndex((limit) => value <= limit);
	return RANKS[index === -1 ? RANKS.length - 1 : index];
}

function read(raw: unknown, kind: StatKind): number | undefined {
	if (kind === 'flag') return typeof raw === 'boolean' ? Number(raw) : undefined;
	return typeof raw === 'number' && Number.isFinite(raw) ? raw : undefined;
}

/**
 * One row per stat VRChat reported for the bundle, ranked where the platform has a limit for it. An
 * analysis without `avatarStats` (a world's, or one VRChat has not finished) gives no rows, so the
 * sizes alone do not make a table.
 */
export function avatarPerformanceRows(analysis: FileAnalysis | undefined, platform: string): AvatarStatRow[] {
	const stats = analysis?.avatarStats;
	if (!stats || typeof stats !== 'object') return [];
	const table = limitsFor(platform);
	const rows: AvatarStatRow[] = [];
	for (const { stat, kind } of STATS) {
		const value = read(stat === 'fileSize' || stat === 'uncompressedSize' ? analysis[stat] : stats[stat], kind);
		if (value === undefined) continue;
		const limits = table?.[stat as RankedStat];
		rows.push(limits ? { stat, kind, value, limits, rank: rankOf(value, limits) } : { stat, kind, value });
	}
	return rows;
}

export function statLabel(stat: AvatarStat): string {
	return STATS.find((entry) => entry.stat === stat)?.label() ?? stat;
}

/** A stat or one of its limits as text: a grouped number, a file size, or yes and no. */
export function formatStat(kind: StatKind, value: number): string {
	if (kind === 'bytes') return formatFileSize(value);
	if (kind === 'flag') return value ? m.dialog_avatar_performance_yes() : m.dialog_avatar_performance_no();
	return value.toLocaleString('en-US');
}

export function rankLabel(rank: PerformanceRank): string {
	switch (rank) {
		case 'Excellent':
			return m.dialog_avatar_tags_performanceRating_Excellent();
		case 'Good':
			return m.dialog_avatar_tags_performanceRating_Good();
		case 'Medium':
			return m.dialog_avatar_tags_performanceRating_Medium();
		case 'Poor':
			return m.dialog_avatar_tags_performanceRating_Poor();
		default:
			return m.dialog_avatar_tags_performanceRating_VeryPoor();
	}
}
