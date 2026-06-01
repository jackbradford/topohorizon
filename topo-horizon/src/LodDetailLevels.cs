using System;

namespace TopoHorizon
{
    /// <summary>
    /// M2.5a-ii: maps chunk-Chebyshev distance from the player to a target
    /// quadtree detail level (0 = finest = 32×32 columns/chunk; each step
    /// halves columns per axis). The server downsamples stored detail-0 grids
    /// to this level before sending, so wire bytes drop ~4× per level.
    ///
    /// Tuned for a 256-chunk LOD ring with real chunks reaching ~32:
    ///   d  ≤  32 : detail 1  (16×16 cols)  — first ring past view distance
    ///   d  ≤  64 : detail 2  (8×8)
    ///   d  ≤ 128 : detail 3  (4×4)
    ///   d  &gt; 128 : detail 4  (2×2)         — rest of the ring
    /// Detail 0 is reserved for the loaded-chunk overlap that the renderer
    /// near-cutoff clips, so it never makes it onto the wire.
    /// </summary>
    public static class LodDetailLevels
    {
        public const int MaxDetail = 4;

        public static int DetailForDistance(int chebChunks)
        {
            if (chebChunks <= 32) return 1;
            if (chebChunks <= 64) return 2;
            if (chebChunks <= 128) return 3;
            return MaxDetail;
        }
    }
}
