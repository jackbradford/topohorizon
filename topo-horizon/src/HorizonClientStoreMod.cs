using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace TopoHorizon
{
    /// <summary>
    /// Client-side companion to HorizonServerMod. Registers the same network
    /// channel (so protobuf-net tag assignment is symmetric), receives
    /// LodSummaryBatch packets, and maintains a Dictionary of (chunkX,
    /// chunkZ) -> LodSummary that ChunkLodRenderer reads from.
    ///
    /// Exposes a SummaryUpdated event so the renderer can rebuild the
    /// affected portion of its mesh without polling.
    /// </summary>
    public class HorizonClientStoreMod : ModSystem
    {
        private readonly Dictionary<(int X, int Z), LodSummary> map = new();

        public event Action<IReadOnlyList<(int X, int Z)>> SummaryUpdated;

        public int Count => map.Count;

        public IReadOnlyDictionary<(int X, int Z), LodSummary> Map => map;

        public bool TryGet(int chunkX, int chunkZ, out LodSummary summary)
            => map.TryGetValue((chunkX, chunkZ), out summary);

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

        public override void Start(ICoreAPI api)
        {
            api.Network
                .RegisterChannel(HorizonServerMod.ChannelName)
                .RegisterMessageType<LodSummaryBatch>();
        }

        public override void StartClientSide(ICoreClientAPI api)
        {
            api.Network
                .GetChannel(HorizonServerMod.ChannelName)
                .SetMessageHandler<LodSummaryBatch>(batch => OnBatch(api, batch));
        }

        private void OnBatch(ICoreClientAPI api, LodSummaryBatch batch)
        {
            int n = batch.Count;
            if (n == 0) return;

            var keys = new List<(int X, int Z)>(n);
            for (int i = 0; i < n; i++)
            {
                int cx = batch.ChunkXs[i];
                int cz = batch.ChunkZs[i];
                var summary = batch.GetSummaryAt(i);
                map[(cx, cz)] = summary;
                keys.Add((cx, cz));
            }
            api.Logger.Notification(
                "[TopoHorizon] Received {0} summaries (store now {1})",
                n, map.Count);
            SummaryUpdated?.Invoke(keys);
        }
    }
}
