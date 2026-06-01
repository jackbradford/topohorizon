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
            }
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
            // One-pass scan: collect candidate keys whose Chebyshev distance
            // ranks in the top `toDrop`. Maintain a running watermark for
            // the smallest dropped distance so we can cheaply reject keys
            // that aren't far enough.
            int watermark = -1;
            foreach (var k in columns.Keys)
            {
                int d = Math.Max(Math.Abs(k.X - pcx), Math.Abs(k.Z - pcz));
                if (_evictScratch.Count < toDrop)
                {
                    _evictScratch.Add(k);
                    if (d > watermark) watermark = d;
                }
                else if (d > watermark)
                {
                    // Replace the closest-so-far in the eviction list with k,
                    // then recompute the watermark. O(toDrop) per replace,
                    // but toDrop is bounded (batches add up to ~100 entries).
                    int closestIdx = 0;
                    int closestDist = int.MaxValue;
                    for (int i = 0; i < _evictScratch.Count; i++)
                    {
                        var ek = _evictScratch[i];
                        int ed = Math.Max(Math.Abs(ek.X - pcx), Math.Abs(ek.Z - pcz));
                        if (ed < closestDist) { closestDist = ed; closestIdx = i; }
                    }
                    if (d > closestDist)
                    {
                        _evictScratch[closestIdx] = k;
                        // Recompute watermark.
                        watermark = 0;
                        for (int i = 0; i < _evictScratch.Count; i++)
                        {
                            var ek = _evictScratch[i];
                            int ed = Math.Max(Math.Abs(ek.X - pcx), Math.Abs(ek.Z - pcz));
                            if (ed > watermark) watermark = ed;
                        }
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
