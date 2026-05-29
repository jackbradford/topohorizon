using Vintagestory.API.Common;

namespace TopoHorizon
{
    /// <summary>
    /// M2.2 voxel-column extraction, shared by the server capture paths and
    /// the client M2.3 near-field renderer. Walks every (x,z) column of a
    /// chunk bottom→top across its sub-chunks, coalescing runs of the same
    /// block id (air skipped) into <see cref="LodSegment"/>s and capturing
    /// block + sky light at each run's top. Read-only: only Unpack_ReadOnly +
    /// getters, never writes.
    /// </summary>
    public static class LodColumnExtractor
    {
        public const int CS = 32;        // GlobalConstants.ChunkSize
        public const byte FullSky = 31;  // MaxLightLevel (32) - 1; sky-exposed faces

        /// <summary>
        /// Extract a detail-0 column grid from a chunk column. column[cy] is
        /// the 32-cube sub-chunk for world Y [cy*32, cy*32+32); null/Empty
        /// entries are treated as air.
        /// </summary>
        public static LodColumnGrid Extract(IWorldChunk[] column, int chunkX, int chunkZ)
        {
            int subCount = column.Length;
            for (int cy = 0; cy < subCount; cy++) column[cy]?.Unpack_ReadOnly();

            var b = new LodColumnGridBuilder(CS, CS * CS * 4);

            for (int z = 0; z < CS; z++)
            {
                for (int x = 0; x < CS; x++)
                {
                    bool inRun = false;
                    int runBlockId = 0, runBottomY = 0;

                    for (int cy = 0; cy < subCount; cy++)
                    {
                        var sub = column[cy];
                        int baseY = cy * CS;

                        if (sub == null || sub.Empty)
                        {
                            if (inRun) { b.Add(MakeSeg(runBottomY, baseY, runBlockId, 0, FullSky)); inRun = false; }
                            continue;
                        }

                        var data = sub.Data;
                        var light = sub.Lighting;
                        for (int ly = 0; ly < CS; ly++)
                        {
                            int idx = (ly * CS + z) * CS + x;
                            int blockId = data[idx];
                            int worldY = baseY + ly;

                            if (blockId == 0)
                            {
                                if (inRun)
                                {
                                    b.Add(MakeSeg(runBottomY, worldY, runBlockId,
                                        (byte)light.GetBlocklight(idx), (byte)light.GetSunlight(idx)));
                                    inRun = false;
                                }
                            }
                            else if (inRun && blockId == runBlockId)
                            {
                                // same block: extend the run
                            }
                            else
                            {
                                if (inRun)
                                    b.Add(MakeSeg(runBottomY, worldY, runBlockId,
                                        (byte)light.GetBlocklight(idx), (byte)light.GetSunlight(idx)));
                                runBlockId = blockId;
                                runBottomY = worldY;
                                inRun = true;
                            }
                        }
                    }

                    if (inRun) b.Add(MakeSeg(runBottomY, subCount * CS, runBlockId, 0, FullSky));
                    b.EndColumn();
                }
            }

            return b.Build(0, chunkX * CS, chunkZ * CS);
        }

        private static LodSegment MakeSeg(int bottomY, int topY, int blockId, byte blockLight, byte skyLight)
            => new LodSegment
            {
                BottomY = (ushort)bottomY,
                TopY = (ushort)topY,
                BlockId = blockId,
                BlockLight = blockLight,
                SkyLight = skyLight,
            };
    }
}
