using System;

namespace TopoHorizon
{
    /// <summary>
    /// M3 clipmap aggregation primitives (see doc/planning.clipmap-horizon.md
    /// §8.1). Combine a 2×2 block of equal-detail child grids — detail-0 chunk
    /// grids at the base, coarser nodes higher up — into one grid covering 2×
    /// the area, then fold it one quadtree step coarser. A level-k node is
    /// <see cref="FoldChildren"/> of its four level-(k-1) children, so the whole
    /// pyramid builds bottom-up with every fold small and bounded (never stitch
    /// detail-0 across a large region at once).
    ///
    /// Pure data — no Vintagestory API — so it unit-tests offline. Reuses
    /// <see cref="LodColumnDownsampler"/> for the coarsening (its per-Y majority
    /// vote is already generic over grid size).
    /// </summary>
    public static class LodNodeAggregator
    {
        /// <summary>
        /// Stitch a 2×2 block of equal-detail child grids into one grid with
        /// twice the columns per edge (same <c>BlockStep</c>/<c>DetailLevel</c>,
        /// double the world span). <paramref name="quadrants"/> is indexed
        /// <c>[qz*2 + qx]</c> where <c>qx=0</c> is the low-X (west) half and
        /// <c>qz=0</c> the low-Z (north) half; a null entry is an all-air
        /// quadrant. All non-null children must share <c>ColumnsPerEdge</c> and
        /// <c>DetailLevel</c>. The target origin (low corner) is derived from
        /// whichever child is present and its quadrant, so a missing low-corner
        /// child is fine. Returns null iff every quadrant is null.
        /// </summary>
        public static LodColumnGrid StitchGrids(LodColumnGrid[] quadrants)
        {
            if (quadrants == null || quadrants.Length != 4)
                throw new ArgumentException(
                    "StitchGrids expects exactly 4 quadrants, indexed [qz*2 + qx].", nameof(quadrants));

            LodColumnGrid refg = null;
            int refIdx = -1, segTotal = 0;
            for (int i = 0; i < 4; i++)
            {
                var g = quadrants[i];
                if (g == null) continue;
                if (refg == null) { refg = g; refIdx = i; }
                else if (g.ColumnsPerEdge != refg.ColumnsPerEdge || g.DetailLevel != refg.DetailLevel)
                    throw new InvalidOperationException(
                        $"StitchGrids: mismatched children (ColumnsPerEdge {g.ColumnsPerEdge} vs "
                        + $"{refg.ColumnsPerEdge}, DetailLevel {g.DetailLevel} vs {refg.DetailLevel}); "
                        + "all quadrants must be the same detail level.");
                segTotal += g.Segments.Length;
            }
            if (refg == null) return null;   // all-air node — caller skips it

            int childN = refg.ColumnsPerEdge;
            int step = refg.BlockStep;
            int detail = refg.DetailLevel;
            int childSpanBlocks = childN * step;
            // Derive the low corner from the reference child and its quadrant,
            // so the origin is correct even when the (qx=0,qz=0) child is null.
            int refqx = refIdx & 1, refqz = refIdx >> 1;
            int originX = refg.OriginBlockX - refqx * childSpanBlocks;
            int originZ = refg.OriginBlockZ - refqz * childSpanBlocks;

            int N = childN * 2;
            var b = new LodColumnGridBuilder(N, segTotal);
            for (int cz = 0; cz < N; cz++)        // row-major: cz outer, cx inner
            {
                int qz = cz >= childN ? 1 : 0;
                int lz = cz - qz * childN;
                for (int cx = 0; cx < N; cx++)
                {
                    int qx = cx >= childN ? 1 : 0;
                    var child = quadrants[qz * 2 + qx];
                    if (child != null)
                    {
                        var col = child.Column(cx - qx * childN, lz);
                        for (int s = 0; s < col.Length; s++) b.Add(col[s]);
                    }
                    b.EndColumn();
                }
            }
            return b.Build(detail, originX, originZ);
        }

        /// <summary>
        /// Fold a 2×2 block of level-(k-1) children into a single level-k node:
        /// stitch, then one quadtree downsample step. The result keeps the
        /// children's <c>ColumnsPerEdge</c> (the fixed per-node column budget),
        /// doubles <c>BlockStep</c>, and covers 2× the span. Returns null iff
        /// every child is null.
        /// </summary>
        public static LodColumnGrid FoldChildren(LodColumnGrid[] quadrants)
        {
            var stitched = StitchGrids(quadrants);
            if (stitched == null) return null;
            return LodColumnDownsampler.DownsampleTo(stitched, stitched.DetailLevel + 1);
        }
    }
}
