using System;

namespace TopoHorizon
{
    /// <summary>
    /// Maps a chunk's Chebyshev distance from the player to a target quadtree
    /// detail level (0 = finest = 32×32 columns/chunk, per-block; each step
    /// halves columns per axis and quarters wire bytes). The server
    /// downsamples stored detail-0 grids to this level before sending.
    ///
    /// **M2.11 — seam-relative, config-driven ramp.** The detail bands are now
    /// measured from the *seam* (the real-chunk edge, <c>seamChunks</c>), not
    /// from absolute distance 0. Each entry of <c>ringWidths</c> is the width
    /// in chunks of one detail band past the seam: <c>ringWidths[0]</c> chunks
    /// of detail 0 immediately past the real chunks, then <c>ringWidths[1]</c>
    /// of detail 1, and so on. Anything past the sum renders at
    /// <see cref="MaxDetail"/>, out to <c>LodChunkRadius</c>.
    ///
    /// Why seam-relative: the old absolute table (detail-0 ≤ cheb 40, then
    /// 2/3/4) coupled the detail you saw at the seam to your view distance. At
    /// max view distance the real-chunk disc (~48 chunks) swallowed the entire
    /// detail-0 band, so the first visible LOD was detail 2 — a resolution
    /// step right at the seam. At small view distances the detail-0 band
    /// ballooned to a huge ring. Measuring from the seam keeps the per-block
    /// ring sitting just past the real chunks at *every* view distance, with a
    /// clean monotone 0→1→2→3→4 progression (the old table skipped detail 1).
    ///
    /// Default ramp (HorizonConfig.LodDetailRingChunks = {8,16,32,64}), in
    /// chunks past the seam:
    ///   detail 0 (per-block, 1 m) :  8   →  256 m
    ///   detail 1 (2 m)           : 16   →  512 m
    ///   detail 2 (4 m)           : 32   → 1024 m
    ///   detail 3 (8 m)           : 64   → 2048 m
    ///   detail 4 (16 m)          : remainder, out to LodChunkRadius
    /// </summary>
    public static class LodDetailLevels
    {
        public const int MaxDetail = 4;

        /// <summary>
        /// Seam-relative detail for a chunk at <paramref name="chebChunks"/>
        /// Chebyshev chunk-distance, given the real-chunk edge at
        /// <paramref name="seamChunks"/> and the per-band widths (chunks) in
        /// <paramref name="ringWidths"/>. Chunks at or inside the seam clamp to
        /// detail 0; missing/empty widths fall back to all-MaxDetail.
        /// </summary>
        public static int DetailForDistance(int chebChunks, int seamChunks, int[] ringWidths)
        {
            int past = chebChunks - seamChunks;
            if (past < 0) past = 0;
            int n = ringWidths != null ? ringWidths.Length : 0;
            int acc = 0;
            for (int d = 0; d < n && d < MaxDetail; d++)
            {
                acc += ringWidths[d];
                if (past < acc) return d;
            }
            return MaxDetail;
        }
    }
}
