// The limits of VRChat's Avatar Performance Ranking System, from its documentation at
// https://creators.vrchat.com/avatars/avatar-performance-ranking-system/ (the "PC Limits" and
// "Mobile Limits" tables). Each stat is keyed by its field in the `avatarStats` of VRChat's file
// analysis and lists the most an avatar may have to still be Excellent, Good, Medium and Poor;
// anything above the last is Very Poor. When VRChat changes a table, change it here only.
//
// Rows of the tables that the file analysis has no field for are left out: Bounds Size (the
// analysis has `bounds`, but not in a form the table's sizes can be safely compared with),
// Raycasts, Face Tracking Operations and Forwarded Parameters.

/** The most a stat may be for Excellent, Good, Medium and Poor, in that order. */
export type RankLimits = readonly [excellent: number, good: number, medium: number, poor: number];

const MB = 1024 * 1024;
/** "False, False, True, True" in the tables: allowed from Medium on. */
const FROM_MEDIUM: RankLimits = [0, 0, 1, 1];
/** "False, False, False, True" in the mobile table: allowed only at Poor. */
const FROM_POOR: RankLimits = [0, 0, 0, 1];

export const PC_LIMITS = {
	totalPolygons: [32_000, 70_000, 70_000, 70_000],
	totalTextureUsage: [40 * MB, 75 * MB, 110 * MB, 150 * MB],
	skinnedMeshCount: [1, 2, 8, 16],
	meshCount: [4, 8, 16, 24],
	materialSlotsUsed: [4, 8, 16, 32],
	physBoneComponentCount: [4, 8, 16, 32],
	physBoneTransformCount: [16, 64, 128, 256],
	physBoneColliderCount: [4, 8, 16, 32],
	physBoneCollisionCheckCount: [32, 128, 256, 512],
	contactCount: [8, 16, 24, 32],
	constraintCount: [100, 250, 300, 350],
	constraintDepth: [20, 50, 80, 100],
	animatorCount: [1, 4, 16, 32],
	boneCount: [75, 150, 256, 400],
	lightCount: [0, 0, 0, 1],
	particleSystemCount: [0, 4, 8, 16],
	totalMaxParticles: [0, 300, 1000, 2500],
	meshParticleMaxPolygons: [0, 1000, 2000, 5000],
	particleTrailsEnabled: FROM_MEDIUM,
	particleCollisionEnabled: FROM_MEDIUM,
	trailRendererCount: [1, 2, 4, 8],
	lineRendererCount: [1, 2, 4, 8],
	clothCount: [0, 1, 1, 1],
	totalClothVertices: [0, 50, 100, 200],
	physicsColliders: [0, 1, 8, 8],
	physicsRigidbodies: [0, 1, 8, 8],
	audioSourceCount: [1, 4, 8, 8]
} as const satisfies Record<string, RankLimits>;

export type RankedStat = keyof typeof PC_LIMITS;

/**
 * Android and iOS. Lights, cloth, physics colliders and rigidbodies, and audio sources have no row:
 * VRChat removes those components on mobile, so they do not count towards the rank there.
 */
export const MOBILE_LIMITS: Partial<Record<RankedStat, RankLimits>> = {
	totalPolygons: [7_500, 10_000, 15_000, 20_000],
	totalTextureUsage: [10 * MB, 18 * MB, 25 * MB, 40 * MB],
	skinnedMeshCount: [1, 1, 2, 2],
	meshCount: [1, 1, 2, 2],
	materialSlotsUsed: [1, 1, 2, 4],
	physBoneComponentCount: [0, 4, 6, 8],
	physBoneTransformCount: [0, 16, 32, 64],
	physBoneColliderCount: [0, 4, 8, 16],
	physBoneCollisionCheckCount: [0, 16, 32, 64],
	contactCount: [2, 4, 8, 16],
	constraintCount: [30, 60, 120, 150],
	constraintDepth: [5, 15, 35, 50],
	animatorCount: [1, 1, 1, 2],
	boneCount: [75, 90, 150, 150],
	particleSystemCount: [0, 0, 0, 2],
	totalMaxParticles: [0, 0, 0, 200],
	meshParticleMaxPolygons: [0, 0, 0, 400],
	particleTrailsEnabled: FROM_POOR,
	particleCollisionEnabled: FROM_POOR,
	trailRendererCount: [0, 0, 0, 1],
	lineRendererCount: [0, 0, 0, 1]
};
