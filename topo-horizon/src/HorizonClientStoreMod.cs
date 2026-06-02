using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace TopoHorizon
{
    /// <summary>
    /// Client-side companion to HorizonServerMod. Registers the same network
    /// channel + message types (so protobuf-net tag assignment is symmetric),
    /// and maintains two stores:
    /// - M1 <see cref="LodSummary"/> map for the heightmap LOD renderer.
    /// - M2.5a-ii <see cref="LodColumnGrid"/> map for the voxel LOD renderer.
    /// Both expose an Updated event so renderers can react without polling.
    /// </summary>
    public class HorizonClientStoreMod : ModSystem
    {
        // M1 summaries (heightmap LOD).
        private readonly Dictionary<(int X, int Z), LodSummary> summaries = new();
        public event Action<IReadOnlyList<(int X, int Z)>> SummaryUpdated;
        public int Count => summaries.Count;
        public IReadOnlyDictionary<(int X, int Z), LodSummary> Map => summaries;
        public bool TryGet(int chunkX, int chunkZ, out LodSummary summary)
            => summaries.TryGetValue((chunkX, chunkZ), out summary);

        // M2.5a-ii column grids (voxel LOD).
        private readonly Dictionary<(int X, int Z), LodColumnGrid> columns = new();
        public event Action<IReadOnlyList<(int X, int Z)>> ColumnsUpdated;
        public event Action<IReadOnlyList<(int X, int Z)>> ColumnsEvicted;
        public int ColumnCount => columns.Count;
        public IReadOnlyDictionary<(int X, int Z), LodColumnGrid> Columns => columns;
        public bool TryGetColumn(int chunkX, int chunkZ, out LodColumnGrid grid)
            => columns.TryGetValue((chunkX, chunkZ), out grid);

        // M2.5b polish: bounded client store. A long-running session would
        // otherwise accumulate every chunk ever streamed (a far wanderer's
        // ~130k chunks × ~500 B = 65 MB resident at one detail level). We
        // evict by Chebyshev distance from the player's chunk position,
        // keeping the visually-relevant working set. The renderer
        // subscribes to ColumnsEvicted to dispose the GPU mesh.
        // 8192 ≈ a 64-chunk-radius active rect — comfortably larger than
        // the LOD render radius (256 chunks in config but bounded by the
        // mesh budget) for foreseeable single-player use; tunable.
        private const int MaxColumns = 8192;
        private readonly List<(int X, int Z)> _evictScratch = new();

        // M2.8 Option 3: client-side persistent LOD cache. Streamed chunks
        // are written to per-region files on disk; on subsequent joins the
        // cache pre-populates `columns` before the server starts streaming,
        // so the LOD ring is visible immediately (instead of the server
        // needing to re-push everything).
        private ClientLodCache cache;
        // Set to true the first time we've flushed at least once after a
        // chunk receive — avoids redundant flushes when the dirty bucket
        // is empty.
        private bool hasDirty;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

        public override void Start(ICoreAPI api)
        {
            api.Network
                .RegisterChannel(HorizonServerMod.ChannelName)
                .RegisterMessageType<LodSummaryBatch>()
                .RegisterMessageType<LodColumnBatch>();
        }

        public override void StartClientSide(ICoreClientAPI api)
        {
            var ch = api.Network.GetChannel(HorizonServerMod.ChannelName);
            ch.SetMessageHandler<LodSummaryBatch>(batch => OnSummaryBatch(api, batch));
            ch.SetMessageHandler<LodColumnBatch>(batch => OnColumnBatch(api, batch));

            // M2.8 Option 3 wiring. Cache directory is global for now (not
            // per-saveGUID) -- the dev box is single-world, and stale data
            // from a different world gets overwritten on the first server
            // push. See doc/notes.client-cache-tradeoffs.md for the
            // per-world isolation discussion.
            string cacheDir = api.GetOrCreateDataPath("topohorizon-cache");
            cache = new ClientLodCache();
            cache.Init(cacheDir);

            // Load existing cache once the world has finalized -- at that
            // point the player position is known so the renderer's
            // nearest-first mesh budget can prioritize relevant chunks.
            api.Event.LevelFinalize += () => LoadCacheIntoStore(api);

            // Periodic flush: write buffered chunks every 30 seconds.
            // Flush also runs on LeaveWorld for clean disconnect.
            api.Event.RegisterGameTickListener(_ =>
            {
                if (hasDirty)
                {
                    int n = cache.Flush();
                    if (n > 0) api.Logger.Notification(
                        "[TopoHorizon] cache flushed {0} dirty regions", n);
                    hasDirty = false;
                }
            }, 30000);

            api.Event.LeaveWorld += () =>
            {
                int n = cache?.Flush() ?? 0;
                if (n > 0) api.Logger.Notification(
                    "[TopoHorizon] cache flushed {0} regions on LeaveWorld", n);
            };
        }

        private void LoadCacheIntoStore(ICoreClientAPI api)
        {
            if (cache == null) return;
            var newKeys = new List<(int X, int Z)>();
            int loaded = cache.LoadAll((cx, cz, grid) =>
            {
                // Server may have already pushed a fresher version during the
                // join handshake -- if so, leave it alone. Otherwise install
                // the cached grid.
                if (!columns.ContainsKey((cx, cz)))
                {
                    columns[(cx, cz)] = grid;
                    newKeys.Add((cx, cz));
                }
            });
            if (newKeys.Count > 0)
            {
                api.Logger.Notification(
                    "[TopoHorizon] loaded {0} LOD chunks from disk cache (store now {1})",
                    newKeys.Count, columns.Count);
                ColumnsUpdated?.Invoke(newKeys);
                if (columns.Count > MaxColumns) EvictFurthest(api);
            }
            else if (loaded == 0)
            {
                api.Logger.Notification(
                    "[TopoHorizon] disk cache empty -- first session in {0}",
                    cache.BaseDir);
            }
        }

        public string CacheStats() => cache?.Stats() ?? "cache not initialized";

        private void OnSummaryBatch(ICoreClientAPI api, LodSummaryBatch batch)
        {
            int n = batch.Count;
            if (n == 0) return;

            var keys = new List<(int X, int Z)>(n);
            for (int i = 0; i < n; i++)
            {
                int cx = batch.ChunkXs[i];
                int cz = batch.ChunkZs[i];
                var summary = batch.GetSummaryAt(i);
                summaries[(cx, cz)] = summary;
                keys.Add((cx, cz));
            }
            api.Logger.Notification(
                "[TopoHorizon] Received {0} summaries (store now {1})",
                n, summaries.Count);
            SummaryUpdated?.Invoke(keys);
        }

        private void OnColumnBatch(ICoreClientAPI api, LodColumnBatch batch)
        {
            if (batch.Grids == null || batch.Grids.Count == 0) return;

            var keys = new List<(int X, int Z)>(batch.Grids.Count);
            foreach (var msg in batch.Grids)
            {
                columns[(msg.ChunkX, msg.ChunkZ)] = msg.ToGrid();
                keys.Add((msg.ChunkX, msg.ChunkZ));
                // M2.8 Option 3: persist to disk cache. EnqueueWrite buffers
                // the raw wire-format msg; the periodic flush ticks merge
                // buffered entries into per-region files.
                cache?.EnqueueWrite(msg.ChunkX, msg.ChunkZ, msg);
            }
            hasDirty = true;
            api.Logger.Notification(
                "[TopoHorizon] Received {0} column grids (store now {1})",
                batch.Grids.Count, columns.Count);
            ColumnsUpdated?.Invoke(keys);
            if (columns.Count > MaxColumns) EvictFurthest(api);
        }

        // Drop the chunks furthest (Chebyshev) from the player until the
        // store is back under the cap. Approximate ordering — we use a
        // single linear scan to find the furthest one, repeated until under
        // cap — which is fine because we only run after batch inserts (10s
        // of batches/sec at worst) and the count delta is bounded.
        private void EvictFurthest(ICoreClientAPI api)
        {
            var pcPos = api.World?.Player?.Entity?.Pos;
            if (pcPos == null) return;
            int pcx = (int)Math.Floor(pcPos.X / 32.0);
            int pcz = (int)Math.Floor(pcPos.Z / 32.0);

            _evictScratch.Clear();
            int toDrop = columns.Count - MaxColumns;
            // One-pass scan: build the top-`toDrop` furthest chunks. Track
            // the *closest* (smallest-d) chunk in the evict list — any new
            // chunk further than that should replace it, regardless of how
            // it compares to the *max* of the evict list. (The prior
            // version gated replacement on d > max-of-evict, which
            // skipped legitimate replacement candidates in the
            // (min, max] range and left the eviction order
            // scan-order-dependent — observed: cardinal-cheb-32 chunks
            // staying evicted while cheb-100+ chunks remained resident.)
            int closestDist = int.MaxValue;
            int closestIdx = -1;
            foreach (var k in columns.Keys)
            {
                int d = Math.Max(Math.Abs(k.X - pcx), Math.Abs(k.Z - pcz));
                if (_evictScratch.Count < toDrop)
                {
                    _evictScratch.Add(k);
                    if (d < closestDist) { closestDist = d; closestIdx = _evictScratch.Count - 1; }
                }
                else if (d > closestDist)
                {
                    _evictScratch[closestIdx] = k;
                    // Recompute the new closest in the evict list.
                    closestDist = int.MaxValue;
                    closestIdx = -1;
                    for (int i = 0; i < _evictScratch.Count; i++)
                    {
                        var ek = _evictScratch[i];
                        int ed = Math.Max(Math.Abs(ek.X - pcx), Math.Abs(ek.Z - pcz));
                        if (ed < closestDist) { closestDist = ed; closestIdx = i; }
                    }
                }
            }

            foreach (var k in _evictScratch) columns.Remove(k);
            ColumnsEvicted?.Invoke(_evictScratch);
            api.Logger.Notification(
                "[TopoHorizon] client store evicted {0} furthest columns (now {1})",
                _evictScratch.Count, columns.Count);
            _evictScratch.Clear();
        }
    }
}
