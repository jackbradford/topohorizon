using System;

namespace TopoHorizon
{
    /// <summary>
    /// M2.5a-ii: maps chunk-Chebyshev distance from the player to a target
    /// quadtree detail level (0 = finest = 32×32 columns/chunk; each step
    /// halves columns per axis). The server downsamples stored detail-0 grids
    /// to this level before sending, so wire bytes drop ~4× per level.
    ///
    /// M2.8: the inner ring (cheb ≤ 40) now streams at detail 0 (per-block,
    /// matches real-chunk resolution). The depth-bias overdraw in the fog
    /// band was making the seam look ragged because LOD voxels (then at
    /// detail 1 / 2-block resolution) didn't align with the per-block real
    /// chunk silhouette. Detail-0 at the seam means LOD voxels are 1 block
    /// wide, so the silhouette where LOD wins over fog-colored real chunks
    /// matches the underlying terrain pixel-for-pixel. Bandwidth cost is
    /// the ~256 chunks at the cheb-32..40 ring × 4× bytes/chunk relative to
    /// detail-1; absolutely tiny compared to the outer-ring totals.
    ///
    /// Tuned for a 256-chunk LOD ring with real chunks reaching ~32:
    ///   d  ≤  40 : detail 0  (32×32 cols, per-block)  — seam ring (M2.8)
    ///   d  ≤  64 : detail 2  (8×8)
    ///   d  ≤ 128 : detail 3  (4×4)
    ///   d  &gt; 128 : detail 4  (2×2)                    — rest of the ring
    /// </summary>
    public static class LodDetailLevels
    {
        public const int MaxDetail = 4;

        public static int DetailForDistance(int chebChunks)
        {
            if (chebChunks <= 40) return 0;
            if (chebChunks <= 64) return 2;
            if (chebChunks <= 128) return 3;
            return MaxDetail;
        }
    }
}
