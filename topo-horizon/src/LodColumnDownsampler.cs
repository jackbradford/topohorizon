namespace TopoHorizon
{
    /// <summary>
    /// M2.4: builds coarser detail levels from a detail-0 column grid by
    /// quadtree downsampling — each step merges 2×2 fine columns into one
    /// coarse column at twice the block spacing, halving columns per axis
    /// (32 → 16 → 8 → 4 → 2 → 1 for a chunk). Coarse columns keep full Y
    /// resolution; only the horizontal sampling coarsens, so silhouettes and
    /// overhangs survive. Far chunks render at a coarse level, which is what
    /// makes a large LOD radius affordable.
    ///
    /// Downsample rule for M2.4 is nearest-neighbor (take the SW sub-column).
    /// Cheap and coherent; averaging/majority for better fidelity is a later
    /// (M2.7) refinement.
    /// </summary>
    public static class LodColumnDownsampler
    {
        /// <summary>One level coarser. ColumnsPerEdge must be even and &gt; 1.</summary>
        public static LodColumnGrid DownsampleOnce(LodColumnGrid fine)
        {
            int coarseEdge = fine.ColumnsPerEdge / 2;
            var b = new LodColumnGridBuilder(coarseEdge, fine.Segments.Length / 2 + 1);
            for (int cz = 0; cz < coarseEdge; cz++)
            {
                for (int cx = 0; cx < coarseEdge; cx++)
                {
                    var src = fine.Column(cx * 2, cz * 2);  // nearest: SW sub-column
                    foreach (var s in src) b.Add(s);
                    b.EndColumn();
                }
            }
            return b.Build(fine.DetailLevel + 1, fine.OriginBlockX, fine.OriginBlockZ);
        }

        /// <summary>
        /// Downsample directly to targetLevel in one pass (vs. chaining
        /// DownsampleOnce). For nearest-neighbor sampling, jumping N levels
        /// is equivalent to picking source column (cx * 2^N, cz * 2^N) at
        /// the destination, so we avoid building N-1 intermediate grids
        /// + their builder allocations + their .ToArray() copies. For
        /// detail 0 → 4 (the common LOD-ring case) this drops from ~3400
        /// segment copies per chunk to ~40 — the dominant cost of
        /// PushColumns at refill rate (300-700 ms ticks observed pre-fix).
        ///
        /// If a future improved downsampler needs neighbor-averaging or
        /// majority sampling, it should iterate level-by-level via
        /// DownsampleOnce; this fast path only applies to nearest-pick.
        /// </summary>
        public static LodColumnGrid DownsampleTo(LodColumnGrid grid, int targetLevel)
        {
            if (targetLevel <= grid.DetailLevel) return grid;
            int steps = targetLevel - grid.DetailLevel;
            int factor = 1 << steps;
            int coarseEdge = grid.ColumnsPerEdge / factor;
            if (coarseEdge < 1) return grid;  // Can't downsample further; return as-is.

            var b = new LodColumnGridBuilder(coarseEdge, grid.Segments.Length / (factor * factor) + 1);
            for (int cz = 0; cz < coarseEdge; cz++)
            {
                for (int cx = 0; cx < coarseEdge; cx++)
                {
                    var src = grid.Column(cx * factor, cz * factor);  // nearest: SW sub-column
                    foreach (var s in src) b.Add(s);
                    b.EndColumn();
                }
            }
            return b.Build(targetLevel, grid.OriginBlockX, grid.OriginBlockZ);
        }
    }
}
