using System.Collections.Generic;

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
    /// Downsample rule (M2.6c): surface-block **majority vote** across the
    /// source 2^L × 2^L footprint. Each source column votes its topmost
    /// segment's block id; the winning block id is the coarse cell's surface
    /// signal. The coarse column inherits the segments of the SW-most source
    /// column matching the winning id, which preserves the full Y profile
    /// (overhangs / cliffs) and emits the visually dominant surface color.
    /// (Replaces M2.4's pure SW-nearest pick, which would render a single
    /// outlier — a stray leaf on a stone hill, for example — as the coarse
    /// cell's whole face.)
    /// </summary>
    public static class LodColumnDownsampler
    {
        /// <summary>One level coarser. ColumnsPerEdge must be even and &gt; 1.</summary>
        public static LodColumnGrid DownsampleOnce(LodColumnGrid fine)
            => DownsampleTo(fine, fine.DetailLevel + 1);

        /// <summary>
        /// Downsample directly to targetLevel in one pass. For nearest-pick
        /// the source column at (cx*2^N, cz*2^N) is sufficient; this version
        /// instead majority-votes the surface block across the
        /// 2^N × 2^N source footprint, then inherits the SW-most matching
        /// column's segments wholesale (full-Y fidelity, accurate-by-vote
        /// surface color).
        ///
        /// Allocates one int->int histogram (reused per coarse cell) per
        /// invocation. Cost per coarse cell: O(factor²) source-column visits
        /// (two passes — vote + pick). Per-chunk: O(target_cells × factor²)
        /// ≈ 2K visits at detail 0→4, comfortably under the per-step
        /// downsample timing observed in M2.5b's instrumentation.
        /// </summary>
        public static LodColumnGrid DownsampleTo(LodColumnGrid grid, int targetLevel)
        {
            if (targetLevel <= grid.DetailLevel) return grid;
            int steps = targetLevel - grid.DetailLevel;
            int factor = 1 << steps;
            int coarseEdge = grid.ColumnsPerEdge / factor;
            if (coarseEdge < 1) return grid;  // Can't downsample further; return as-is.

            var b = new LodColumnGridBuilder(coarseEdge, grid.Segments.Length / (factor * factor) + 1);
            // Reused per coarse cell; cleared, not reallocated.
            var votes = new Dictionary<int, int>(8);

            for (int cz = 0; cz < coarseEdge; cz++)
            {
                for (int cx = 0; cx < coarseEdge; cx++)
                {
                    int srcX0 = cx * factor;
                    int srcZ0 = cz * factor;

                    votes.Clear();
                    for (int dz = 0; dz < factor; dz++)
                    {
                        for (int dx = 0; dx < factor; dx++)
                        {
                            var c = grid.Column(srcX0 + dx, srcZ0 + dz);
                            if (c.Length == 0) continue;
                            int surface = c[c.Length - 1].BlockId;
                            votes.TryGetValue(surface, out int n);
                            votes[surface] = n + 1;
                        }
                    }

                    if (votes.Count == 0)
                    {
                        // All source columns empty → emit empty column.
                        b.EndColumn();
                        continue;
                    }

                    int majority = 0;
                    int bestCount = -1;
                    foreach (var kv in votes)
                    {
                        // Deterministic tiebreaker: lower block id wins on tied
                        // counts. Avoids dict-iteration-order flicker between
                        // calls when two surface blocks have equal votes.
                        if (kv.Value > bestCount || (kv.Value == bestCount && kv.Key < majority))
                        {
                            bestCount = kv.Value;
                            majority = kv.Key;
                        }
                    }

                    // Pick the SW-most source column whose surface matches the
                    // majority. Falls through to the literal SW (0,0) column
                    // if no match (shouldn't happen — majority came from a
                    // real source column — but stay defensive).
                    int chX = srcX0, chZ = srcZ0;
                    bool found = false;
                    for (int dz = 0; dz < factor && !found; dz++)
                    {
                        for (int dx = 0; dx < factor && !found; dx++)
                        {
                            var c = grid.Column(srcX0 + dx, srcZ0 + dz);
                            if (c.Length > 0 && c[c.Length - 1].BlockId == majority)
                            {
                                chX = srcX0 + dx;
                                chZ = srcZ0 + dz;
                                found = true;
                            }
                        }
                    }

                    var chosen = grid.Column(chX, chZ);
                    foreach (var s in chosen) b.Add(s);
                    b.EndColumn();
                }
            }
            return b.Build(targetLevel, grid.OriginBlockX, grid.OriginBlockZ);
        }
    }
}
