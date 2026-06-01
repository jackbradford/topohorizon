using System.Collections.Generic;

namespace TopoHorizon
{
    /// <summary>
    /// M2.5b seam: the server's cache of downsampled (coarse-detail) grids,
    /// keyed by (chunkX, chunkZ, detail). PushColumns consults this before
    /// running <see cref="LodColumnDownsampler.DownsampleTo"/>, so a chunk
    /// pushed to multiple players at the same detail (or re-pushed after a
    /// detail-level transition) skips the work. The interface boundary is
    /// kept narrow so the future <c>CoarseCachePersist</c> toggle — disk-
    /// backed regions for cold-start hits — can drop in here without
    /// touching the streaming code (see architecture §2).
    /// </summary>
    public interface ICoarseCache
    {
        bool TryGet(int chunkX, int chunkZ, int detail, out LodColumnGrid grid);
        void Put(int chunkX, int chunkZ, int detail, LodColumnGrid grid);
        /// <summary>
        /// Drop all detail levels for a chunk (block edit or re-peek). Cheap
        /// when the chunk isn't cached.
        /// </summary>
        void Invalidate(int chunkX, int chunkZ);
        int Count { get; }
    }

    /// <summary>
    /// Memory-LRU implementation. Bounded by entry count (chunks * detail
    /// levels). Tracked O(1) for Get/Put via a per-key dictionary node into
    /// a linked-list. Invalidate is O(D) where D is the number of distinct
    /// detail levels cached for a chunk (5 in current ramp).
    ///
    /// **Thread-safe.** Single internal lock so PushColumns (main thread)
    /// and OnChunkPeeked's off-thread extract callback (worker thread) can
    /// share it. Contention is brief — operations are pure memory.
    /// </summary>
    public sealed class MemoryCoarseCache : ICoarseCache
    {
        private sealed class Entry
        {
            public (int X, int Z, int Detail) Key;
            public LodColumnGrid Grid;
        }

        private readonly int maxEntries;
        private readonly object lockObj = new();
        private readonly Dictionary<(int X, int Z, int Detail), LinkedListNode<Entry>> map = new();
        private readonly LinkedList<Entry> lru = new();
        // Optional reverse-index by (cx, cz) → set of detail levels currently
        // cached, so Invalidate is bounded by detail-levels-per-chunk rather
        // than the full map size.
        private readonly Dictionary<(int X, int Z), List<int>> byChunk = new();

        public MemoryCoarseCache(int maxEntries)
        {
            this.maxEntries = maxEntries;
        }

        public int Count
        {
            get { lock (lockObj) return map.Count; }
        }

        public bool TryGet(int chunkX, int chunkZ, int detail, out LodColumnGrid grid)
        {
            lock (lockObj)
            {
                if (map.TryGetValue((chunkX, chunkZ, detail), out var node))
                {
                    lru.Remove(node);
                    lru.AddFirst(node);
                    grid = node.Value.Grid;
                    return true;
                }
                grid = null;
                return false;
            }
        }

        public void Put(int chunkX, int chunkZ, int detail, LodColumnGrid grid)
        {
            var key = (chunkX, chunkZ, detail);
            lock (lockObj)
            {
                if (map.TryGetValue(key, out var existing))
                {
                    existing.Value.Grid = grid;
                    lru.Remove(existing);
                    lru.AddFirst(existing);
                    return;
                }
                var node = lru.AddFirst(new Entry { Key = key, Grid = grid });
                map[key] = node;
                if (!byChunk.TryGetValue((chunkX, chunkZ), out var details))
                {
                    details = new List<int>(4);
                    byChunk[(chunkX, chunkZ)] = details;
                }
                details.Add(detail);

                while (map.Count > maxEntries)
                {
                    var victim = lru.Last;
                    if (victim == null) break;
                    lru.RemoveLast();
                    var vk = victim.Value.Key;
                    map.Remove(vk);
                    if (byChunk.TryGetValue((vk.X, vk.Z), out var ds))
                    {
                        ds.Remove(vk.Detail);
                        if (ds.Count == 0) byChunk.Remove((vk.X, vk.Z));
                    }
                }
            }
        }

        public void Invalidate(int chunkX, int chunkZ)
        {
            lock (lockObj)
            {
                if (!byChunk.TryGetValue((chunkX, chunkZ), out var details)) return;
                foreach (var d in details)
                {
                    if (map.TryGetValue((chunkX, chunkZ, d), out var node))
                    {
                        lru.Remove(node);
                        map.Remove((chunkX, chunkZ, d));
                    }
                }
                byChunk.Remove((chunkX, chunkZ));
            }
        }
    }
}
