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

        /// <summary>Downsample to (at most) targetLevel, stopping at 1 column.</summary>
        public static LodColumnGrid DownsampleTo(LodColumnGrid grid, int targetLevel)
        {
            while (grid.DetailLevel < targetLevel && grid.ColumnsPerEdge > 1)
                grid = DownsampleOnce(grid);
            return grid;
        }
    }
}
