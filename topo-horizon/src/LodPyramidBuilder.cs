using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace TopoHorizon
{
    /// <summary>
    /// M3/P3 pyramid build orchestration: folds the clipmap node pyramid
    /// bottom-up from level-0 (detail-0 chunk grids in <see cref="LodColumnStore"/>)
    /// using <see cref="LodNodeAggregator"/>.
    ///
    /// The bulk build (<see cref="FoldRange"/>) is driven by PARENT REGION and
    /// goes straight to/from region files, bypassing the store caches: a parent
    /// region's nodes read exactly the 2×2 child regions beneath it, and each
    /// child region belongs to exactly one parent region, so across a level every
    /// child region is read once and every parent region written once. That makes
    /// it embarrassingly parallel with no eviction/worker contention — the fix for
    /// the cache-thrashing single-threaded fold (doc/planning.clipmap-horizon.md
    /// §13). The incremental edit path (<see cref="RefoldAncestors"/>) still folds
    /// through the live store cache, which is correct for one node chain.
    ///
    /// Level-0 fill (extending detail-0 world-wide from the savegame) is a
    /// separate, engine-bound step (the <c>/fillbase</c> command); this class
    /// only folds whatever level-0 is already present.
    /// </summary>
    public static class LodPyramidBuilder
    {
        private const int RegionShift = 4;            // 16 nodes per region edge (matches the stores)
        private const int RegionNodes = 1 << RegionShift;

        /// <summary>
        /// Fold every node overlapping the chunk box [cx0,cx1]×[cz0,cz1] for
        /// levels 1..<paramref name="maxLevel"/>, bottom-up (each level reads the
        /// level below — level 1 from level-0 chunk grids, etc., so children always
        /// exist before parents). Each level is folded in parallel across parent
        /// regions and written directly to disk, so the next level reads it from
        /// disk; no <c>SaveAll</c> is needed. Empty (all-air) nodes are skipped.
        /// <paramref name="onLevelDone"/> reports (level, nodesWritten,
        /// nodesScanned) after each level. Returns total non-empty nodes written.
        /// </summary>
        public static int FoldRange(LodNodePyramid pyr, int cx0, int cz0, int cx1, int cz1,
                                    int maxLevel, Action<int, int, int> onLevelDone = null)
        {
            if (cx1 < cx0) (cx0, cx1) = (cx1, cx0);
            if (cz1 < cz0) (cz0, cz1) = (cz1, cz0);

            int maxDoP = Math.Max(1, Environment.ProcessorCount - 1);
            int written = 0;

            for (int level = 1; level <= maxLevel; level++)
            {
                int childLevel = level - 1;
                int nx0 = LodNodePyramid.ChunkToNode(cx0, level);
                int nx1 = LodNodePyramid.ChunkToNode(cx1, level);
                int nz0 = LodNodePyramid.ChunkToNode(cz0, level);
                int nz1 = LodNodePyramid.ChunkToNode(cz1, level);

                var regions = new List<(int RX, int RZ)>();
                for (int rz = nz0 >> RegionShift; rz <= nz1 >> RegionShift; rz++)
                    for (int rx = nx0 >> RegionShift; rx <= nx1 >> RegionShift; rx++)
                        regions.Add((rx, rz));

                int built = 0, scanned = 0;
                var sync = new object();
                Parallel.ForEach(regions,
                    new ParallelOptions { MaxDegreeOfParallelism = maxDoP },
                    pr =>
                    {
                        // Merge the 2×2 child regions below this parent region
                        // (children keyed by child-level node coord). Each is read
                        // exactly once across the whole level.
                        var children = new Dictionary<(int X, int Z), LodColumnGrid>();
                        for (int cz = 2 * pr.RZ; cz <= 2 * pr.RZ + 1; cz++)
                            for (int cx = 2 * pr.RX; cx <= 2 * pr.RX + 1; cx++)
                                foreach (var kv in pyr.LoadRegionFile(cx, cz, childLevel))
                                    children[kv.Key] = kv.Value;

                        var parents = new Dictionary<(int X, int Z), LodColumnGrid>();
                        int pnx0 = Math.Max(nx0, pr.RX << RegionShift);
                        int pnx1 = Math.Min(nx1, (pr.RX << RegionShift) + RegionNodes - 1);
                        int pnz0 = Math.Max(nz0, pr.RZ << RegionShift);
                        int pnz1 = Math.Min(nz1, (pr.RZ << RegionShift) + RegionNodes - 1);
                        int lscn = 0;
                        for (int nz = pnz0; nz <= pnz1; nz++)
                            for (int nx = pnx0; nx <= pnx1; nx++)
                            {
                                lscn++;
                                var folded = FoldFromChildren(children, nx, nz);
                                if (folded != null) parents[(nx, nz)] = folded;
                            }
                        if (parents.Count > 0) pyr.SaveRegionFile(pr.RX, pr.RZ, level, parents);
                        lock (sync) { built += parents.Count; scanned += lscn; }
                    });

                written += built;
                onLevelDone?.Invoke(level, built, scanned);
            }
            return written;
        }

        /// <summary>
        /// Re-fold the ancestor node chain above an edited chunk (cx,cz), levels
        /// 1..<paramref name="maxLevel"/>. Each level's node is rebuilt from its
        /// current children (the level just rebuilt below it); an all-air result
        /// is invalidated. The caller must have committed the edited chunk's
        /// level-0 grid first (so the level-1 fold reads it). Used by the edit
        /// path; cheap (one node per level), so it folds through the live store
        /// cache rather than whole region files.
        /// </summary>
        public static void RefoldAncestors(LodNodePyramid pyr, int chunkX, int chunkZ, int maxLevel)
        {
            for (int level = 1; level <= maxLevel; level++)
            {
                int nx = LodNodePyramid.ChunkToNode(chunkX, level);
                int nz = LodNodePyramid.ChunkToNode(chunkZ, level);
                var folded = FoldNode(pyr, nx, nz, level);
                if (folded != null) pyr.Put(nx, nz, level, folded);
                else pyr.Invalidate(nx, nz, level);
            }
        }

        // Fold one node from four children gathered out of a pre-loaded child-
        // region dict (bulk build path). Quadrant order matches LodNodeAggregator:
        // [qz*2+qx], qx/qz=0 = low. Missing child = all-air (null).
        private static LodColumnGrid FoldFromChildren(
            Dictionary<(int X, int Z), LodColumnGrid> children, int nx, int nz)
        {
            int lx = LodNodePyramid.ChildNodeCoord(nx, 0), hx = LodNodePyramid.ChildNodeCoord(nx, 1);
            int lz = LodNodePyramid.ChildNodeCoord(nz, 0), hz = LodNodePyramid.ChildNodeCoord(nz, 1);
            var q = new LodColumnGrid[4];
            children.TryGetValue((lx, lz), out q[0]);   // sw (qx0,qz0)
            children.TryGetValue((hx, lz), out q[1]);   // se (qx1,qz0)
            children.TryGetValue((lx, hz), out q[2]);   // nw (qx0,qz1)
            children.TryGetValue((hx, hz), out q[3]);   // ne (qx1,qz1)
            return LodNodeAggregator.FoldChildren(q);
        }

        // Fold one node (nx,nz,level) from its four level-(level-1) children via
        // the live store cache (edit path). Quadrant order as above.
        private static LodColumnGrid FoldNode(LodNodePyramid pyr, int nx, int nz, int level)
        {
            int child = level - 1;
            int lx = LodNodePyramid.ChildNodeCoord(nx, 0), hx = LodNodePyramid.ChildNodeCoord(nx, 1);
            int lz = LodNodePyramid.ChildNodeCoord(nz, 0), hz = LodNodePyramid.ChildNodeCoord(nz, 1);
            var q = new LodColumnGrid[4];
            pyr.TryGet(lx, lz, child, out q[0]);   // sw (qx0,qz0)
            pyr.TryGet(hx, lz, child, out q[1]);   // se (qx1,qz0)
            pyr.TryGet(lx, hz, child, out q[2]);   // nw (qx0,qz1)
            pyr.TryGet(hx, hz, child, out q[3]);   // ne (qx1,qz1)
            return LodNodeAggregator.FoldChildren(q);
        }
    }
}
