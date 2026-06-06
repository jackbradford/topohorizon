using System;

namespace TopoHorizon
{
    /// <summary>
    /// M3/P3 pyramid build orchestration: folds the clipmap node pyramid
    /// bottom-up from level-0 (detail-0 chunk grids in <see cref="LodColumnStore"/>)
    /// using <see cref="LodNodeAggregator"/>. Pure orchestration over a
    /// <see cref="LodNodePyramid"/> (whose stores are thread-safe), so it runs
    /// off the main thread — both the <c>/buildpyramid</c> sweep and the
    /// edit-driven re-fold call it from a worker. See
    /// doc/planning.clipmap-horizon.md §8.1/§8.4.
    ///
    /// Level-0 fill (extending detail-0 world-wide from the savegame) is a
    /// separate, engine-bound step (the <c>/fillbase</c> command); this class
    /// only folds whatever level-0 is already present.
    /// </summary>
    public static class LodPyramidBuilder
    {
        /// <summary>
        /// Fold every node overlapping the chunk box [cx0,cx1]×[cz0,cz1] for
        /// levels 1..<paramref name="maxLevel"/>, bottom-up (each level reads
        /// the level below — level 1 from level-0 chunk grids, etc., so children
        /// always exist before parents). Empty (all-air) nodes are skipped, not
        /// stored. Does NOT call <c>SaveAll</c> — the caller flushes when done.
        /// <paramref name="onLevelDone"/> reports (level, nodesWritten,
        /// nodesScanned) after each level. Returns total non-empty nodes written.
        /// </summary>
        public static int FoldRange(LodNodePyramid pyr, int cx0, int cz0, int cx1, int cz1,
                                    int maxLevel, Action<int, int, int> onLevelDone = null)
        {
            if (cx1 < cx0) (cx0, cx1) = (cx1, cx0);
            if (cz1 < cz0) (cz0, cz1) = (cz1, cz0);

            int written = 0;
            for (int level = 1; level <= maxLevel; level++)
            {
                int nx0 = LodNodePyramid.ChunkToNode(cx0, level);
                int nx1 = LodNodePyramid.ChunkToNode(cx1, level);
                int nz0 = LodNodePyramid.ChunkToNode(cz0, level);
                int nz1 = LodNodePyramid.ChunkToNode(cz1, level);
                int built = 0, scanned = 0;
                for (int nz = nz0; nz <= nz1; nz++)
                    for (int nx = nx0; nx <= nx1; nx++)
                    {
                        scanned++;
                        var folded = FoldNode(pyr, nx, nz, level);
                        if (folded != null)
                        {
                            pyr.Put(nx, nz, level, folded);
                            written++;
                            built++;
                        }
                    }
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
        /// path; cheap (one node per level).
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

        // Fold one node (nx,nz,level) from its four level-(level-1) children.
        // Quadrant order matches LodNodeAggregator: [qz*2+qx], qx/qz=0 = low.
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
