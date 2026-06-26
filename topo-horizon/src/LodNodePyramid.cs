namespace TopoHorizon
{
    /// <summary>
    /// M3/P2 unified accessor over the voxel LOD pyramid: routes level 0 to the
    /// existing per-chunk <see cref="LodColumnStore"/> (a level-0 node == a
    /// detail-0 chunk grid, so no second copy of the ~45 GB base) and levels ≥ 1
    /// to <see cref="LodNodeStore"/>. Lets the build (P3) and clipmap renderer
    /// (P4) treat the whole pyramid level-agnostically. See
    /// doc/planning.clipmap-horizon.md §8.2.
    ///
    /// <see cref="Put"/> is the BUILD path: synchronous in-memory at both
    /// levels (the P3 sweep runs off the main thread), flushed by
    /// <see cref="SaveAll"/>. The live in-game capture path keeps writing
    /// detail-0 through <c>LodColumnStore.SchedulePut</c> directly, not here.
    /// </summary>
    public sealed class LodNodePyramid
    {
        public const int ChunkBlocks = 32;          // GlobalConstants.ChunkSize

        private readonly LodColumnStore level0;      // per-chunk detail-0 (level 0)
        private readonly LodNodeStore nodes;         // aggregated nodes (levels ≥ 1)

        public LodNodePyramid(LodColumnStore level0, LodNodeStore nodes)
        {
            this.level0 = level0;
            this.nodes = nodes;
        }

        // --- node-coordinate geometry (canonical) ----------------------------

        /// <summary>Chunks per node edge at <paramref name="level"/> = 2^level.</summary>
        public static int NodeChunks(int level) => 1 << level;
        /// <summary>Blocks per node edge at <paramref name="level"/> = 32·2^level.</summary>
        public static int NodeSpanBlocks(int level) => ChunkBlocks << level;
        /// <summary>The level-<paramref name="level"/> node a chunk falls in (floor-div, negative-safe).</summary>
        public static int ChunkToNode(int chunkCoord, int level) => chunkCoord >> level;
        /// <summary>World block coordinate of a node's low corner.</summary>
        public static int NodeOriginBlock(int nodeCoord, int level) => nodeCoord * NodeSpanBlocks(level);
        /// <summary>The level-(level+1) parent that contains this node.</summary>
        public static int ParentNodeCoord(int nodeCoord) => nodeCoord >> 1;
        /// <summary>A node's level-(level-1) child along one axis: q ∈ {0,1} (0 = low).</summary>
        public static int ChildNodeCoord(int nodeCoord, int q) => 2 * nodeCoord + q;

        // --- routed store access ---------------------------------------------

        public bool TryGetIfResident(int nodeX, int nodeZ, int level, out LodColumnGrid grid)
            => level == 0
                ? level0.TryGetIfResident(nodeX, nodeZ, out grid)
                : nodes.TryGetIfResident(nodeX, nodeZ, level, out grid);

        public bool Has(int nodeX, int nodeZ, int level)
            => level == 0 ? level0.Has(nodeX, nodeZ) : nodes.Has(nodeX, nodeZ, level);

        // Store residency telemetry -- if NodeResident stays pinned at NodeCap with
        // a never-draining load backlog, the cache is thrashing (cap too small).
        public int NodeResident => nodes.ResidentRegionCount;
        public int NodeCap => nodes.MaxResidentRegions;
        public long NodeCompletedLoads => nodes.CompletedLoadCount;

        // Level-0 (per-block column) store telemetry + cap control. The clipmap
        // renderer sizes this independently of the node store to its measured ring
        // working set (LodLevel0StoreRegions = 0 / auto), since a level-0 region is
        // ~10x bigger than a node region. See [[project-topo-horizon-anti-pop]].
        public int Level0Resident => level0.ResidentRegionCount;
        public int Level0Cap => level0.MaxResidentRegions;
        public void SetLevel0Cap(int n) => level0.MaxResidentRegions = System.Math.Max(1, n);

        public void ScheduleLoad(int nodeX, int nodeZ, int level)
        {
            if (level == 0) level0.ScheduleLoad(nodeX, nodeZ);
            else nodes.ScheduleLoad(nodeX, nodeZ, level);
        }

        /// <summary>Blocking lookup (one-shot / off-main-thread — the build's fold reads children this way).</summary>
        public bool TryGet(int nodeX, int nodeZ, int level, out LodColumnGrid grid)
            => level == 0 ? level0.TryGet(nodeX, nodeZ, out grid) : nodes.TryGet(nodeX, nodeZ, level, out grid);

        /// <summary>Store a node (build path; synchronous in-memory, flush via <see cref="SaveAll"/>).</summary>
        public void Put(int nodeX, int nodeZ, int level, LodColumnGrid grid)
        {
            if (level == 0) level0.Put(nodeX, nodeZ, grid);
            else nodes.Put(nodeX, nodeZ, level, grid);
        }

        public void Invalidate(int nodeX, int nodeZ, int level)
        {
            if (level == 0) level0.Remove(nodeX, nodeZ);
            else nodes.Invalidate(nodeX, nodeZ, level);
        }

        // --- off-cache region I/O (parallel build fold; see LodPyramidBuilder) --

        /// <summary>Read one whole region file straight to a dict, off the store
        /// caches — routed by level (0 → columnStore, ≥1 → nodeStore).</summary>
        public System.Collections.Generic.Dictionary<(int X, int Z), LodColumnGrid>
            LoadRegionFile(int rx, int rz, int level)
            => level == 0 ? level0.LoadRegionFile(rx, rz) : nodes.LoadRegionFile(rx, rz, level);

        /// <summary>Write one node region file directly (levels ≥1 only — level-0
        /// detail-0 is produced by fillbase, never the fold).</summary>
        public void SaveRegionFile(int rx, int rz, int level,
            System.Collections.Generic.IReadOnlyDictionary<(int X, int Z), LodColumnGrid> grids)
        {
            if (level == 0)
                throw new System.ArgumentException("level-0 is filled by fillbase, not the fold");
            nodes.SaveRegionFile(rx, rz, level, grids);
        }

        public void SaveAll()
        {
            level0.SaveAll();
            nodes.SaveAll();
        }

        /// <summary>Stop both stores' background worker threads (e.g. read-only
        /// client use on renderer dispose). LodColumnStore is shared with the
        /// server's capture path — only call Shutdown on a pyramid that owns its
        /// stores (the client clipmap renderer), not the server's.</summary>
        public void Shutdown()
        {
            level0.Shutdown();
            nodes.Shutdown();
        }
    }
}
