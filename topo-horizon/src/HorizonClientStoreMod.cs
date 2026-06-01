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
        public int ColumnCount => columns.Count;
        public IReadOnlyDictionary<(int X, int Z), LodColumnGrid> Columns => columns;
        public bool TryGetColumn(int chunkX, int chunkZ, out LodColumnGrid grid)
            => columns.TryGetValue((chunkX, chunkZ), out grid);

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
        }
    }
}
