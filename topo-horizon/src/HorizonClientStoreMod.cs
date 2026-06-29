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
        // M2.9: guard so the 30 s tick listener never spawns a second
        // flush while one is still running on the threadpool. Volatile
        // because the Task.Run continuation clears it from a different
        // thread than the tick listener that reads it.
        private volatile bool flushInProgress;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

        public override void Start(ICoreAPI api)
        {
            api.Network
                .RegisterChannel(HorizonServerMod.ChannelName)
                .RegisterMessageType<LodSummaryBatch>()
                .RegisterMessageType<LodColumnBatch>()
                // M4 clipmap distribution/sync (must match HorizonServerMod.Start order).
                .RegisterMessageType<LodClipmapHandshake>()
                .RegisterMessageType<LodClipmapSyncRequest>()
                .RegisterMessageType<LodClipmapDelta>();
        }

        public override void StartClientSide(ICoreClientAPI api)
        {
            // R1: in clipmap mode the renderer reads the node pyramid from disk, so
            // this voxel/summary store is dead weight — skip the message handlers and
            // the disk-cache load (the channel + message types are still registered
            // in Start() for protocol match). Client RAM + startup win.
            if (HorizonConfig.Load(api).IsClipmap)
            {
                api.Logger.Notification("[TopoHorizon] DataSource=clipmap -> client voxel/summary store disabled (renderer reads the pyramid from disk).");
                return;
            }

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

            // M2.9: periodic flush, OFF THE MAIN THREAD. The flush iterates
            // dirty regions and does ~5 MB read + merge + ~5 MB write per
            // region. With 100-200 dirty regions accumulating per 30 s
            // (e.g. during walking), the previous inline flush was 1-2 s
            // of synchronous disk I/O on the game thread -- visible to the
            // user as "game stops responding for a second or two."
            // Task.Run + flushInProgress guard keeps it parallel-safe:
            // ClientLodCache.Flush takes a snapshot under its internal lock,
            // releases the lock, then does file I/O outside. EnqueueWrite
            // calls during the flush land in the next dirty bucket and get
            // picked up by the next flush tick. Crash before flush
            // completes: lose chunks written since the last flush -- they
            // re-stream from server on next session, same as if the user
            // disconnected mid-session.
            api.Event.RegisterGameTickListener(_ =>
            {
                if (!hasDirty || flushInProgress) return;
                flushInProgress = true;
                hasDirty = false;
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        int n = cache.Flush();
                        if (n > 0) api.Logger.Notification(
                            "[TopoHorizon] cache flushed {0} dirty regions (off-thread)", n);
                    }
                    catch (Exception ex)
                    {
                        api.Logger.Error(
                            "[TopoHorizon] cache flush failed: {0}", ex);
                    }
                    finally
                    {
                        flushInProgress = false;
                    }
                });
            }, 30000);

            // LeaveWorld: synchronous final flush. Disconnect already
            // produces a noticeable stall in VS (chunk unloads, save game
            // events), so the extra second is acceptable for a clean
            // disconnect. Also: any in-flight off-thread flush from the
            // last tick will finish before the process actually exits
            // because Task.Run uses ThreadPool threads.
            api.Event.LeaveWorld += () =>
            {
                // Spin briefly if an off-thread flush is mid-write so we
                // don't lose its work to a concurrent SaveRegion.
                int spinMs = 0;
                while (flushInProgress && spinMs < 2000)
                {
                    System.Threading.Thread.Sleep(50);
                    spinMs += 50;
                }
                int n = cache?.Flush() ?? 0;
                if (n > 0) api.Logger.Notification(
                    "[TopoHorizon] cache flushed {0} regions on LeaveWorld", n);
            };
        }

        private void LoadCacheIntoStore(ICoreClientAPI api)
        {
            if (cache == null) return;

            // Player position drives "nearest first" sorting so we only load
            // chunks that fit in the active working set. Loading everything
            // (a fully-populated Portland cache can be 250k+ chunks) triggers
            // an O(N*toDrop) eviction cascade that starves the mesh budget
            // and somehow leaves the nearest chunks orphaned in the dirty
            // queue. Cap the load to MaxColumns; the rest stays on disk for
            // future sessions where the player has walked closer to them.
            var pos = api.World?.Player?.Entity?.Pos;
            int pcx = pos == null ? 0 : (int)Math.Floor(pos.X / 32.0);
            int pcz = pos == null ? 0 : (int)Math.Floor(pos.Z / 32.0);

            // Gather then sort. A 250k-entry list is ~5 MB transient; sort is
            // O(N log N) = ~5M comparisons, well under a second.
            var all = new List<(int X, int Z, LodColumnGrid Grid, int Cheb)>();
            int totalOnDisk = cache.LoadAll((cx, cz, grid) =>
            {
                int cheb = Math.Max(Math.Abs(cx - pcx), Math.Abs(cz - pcz));
                all.Add((cx, cz, grid, cheb));
            });
            if (totalOnDisk == 0)
            {
                api.Logger.Notification(
                    "[TopoHorizon] disk cache empty -- first session in {0}",
                    cache.BaseDir);
                return;
            }
            all.Sort((a, b) => a.Cheb.CompareTo(b.Cheb));

            int limit = Math.Min(all.Count, MaxColumns);
            var newKeys = new List<(int X, int Z)>(limit);
            for (int i = 0; i < limit; i++)
            {
                var entry = all[i];
                // Server may have already pushed a fresher version during
                // the join handshake -- if so, leave it alone.
                if (!columns.ContainsKey((entry.X, entry.Z)))
                {
                    columns[(entry.X, entry.Z)] = entry.Grid;
                    newKeys.Add((entry.X, entry.Z));
                }
            }
            if (newKeys.Count > 0)
            {
                int farthestKept = limit > 0 ? all[limit - 1].Cheb : 0;
                api.Logger.Notification(
                    "[TopoHorizon] loaded {0} nearest LOD chunks from disk cache (of {1} total on disk; farthest kept = cheb {2}; store now {3})",
                    newKeys.Count, all.Count, farthestKept, columns.Count);
                ColumnsUpdated?.Invoke(newKeys);
                // No eviction needed -- we capped the load at MaxColumns.
            }
        }

        public string CacheStats() => cache?.Stats() ?? "cache not initialized";

        /// <summary>
        /// M2.9: purge the on-disk LOD cache (and its un-flushed write
        /// buffer). Escape valve for the stale-experiment-data scenario — an
        /// earlier `emitall` run can leave inner-disc LOD persisted in the
        /// cache that reloads on every join (see
        /// doc/notes.lag-and-close-lod.md issue 2.1). Deliberately does NOT
        /// touch the in-memory `columns` store: the server's per-player
        /// SentDetail tracks what the client holds and won't re-push dropped
        /// chunks until a detail-band change, so evicting resident columns
        /// would blank the legitimately-streamed far ring until the player
        /// walks. The nearCutoff (LodNearCutoffBlocks) already hides the
        /// resident inner-disc stale chunks this session; clearing disk stops
        /// them reloading next session. Returns a human-readable summary.
        /// </summary>
        public string ClearDiskCache()
        {
            int files = cache?.Clear() ?? 0;
            return $"cleared {files} disk cache region file(s); " +
                   $"{columns.Count} in-memory columns left intact (rejoin for a fully clean store)";
        }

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
