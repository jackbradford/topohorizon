using System.Collections.Generic;
using ProtoBuf;

namespace TopoHorizon
{
    /// <summary>
    /// Wire/disk representation of a <see cref="LodColumnGrid"/>. Used for both
    /// the region store files (M2.5a) and the streaming message (M2.5a-ii), so
    /// the format is defined once. Segments are packed into parallel int arrays
    /// (protobuf packs these compactly):
    ///   PackedY = (BottomY &lt;&lt; 16) | TopY      (both fit in 16 bits)
    ///   PackedLight = (BlockLight &lt;&lt; 8) | SkyLight
    /// </summary>
    [ProtoContract]
    public class LodColumnGridMsg
    {
        [ProtoMember(1)] public int ChunkX;
        [ProtoMember(2)] public int ChunkZ;
        [ProtoMember(3)] public int Detail;
        [ProtoMember(4)] public int ColumnsPerEdge;
        [ProtoMember(5)] public int OriginBlockX;
        [ProtoMember(6)] public int OriginBlockZ;
        [ProtoMember(7)] public int[] ColumnStart;
        [ProtoMember(8)] public int[] SegPackedY;
        [ProtoMember(9)] public int[] SegBlockId;
        [ProtoMember(10)] public int[] SegPackedLight;

        public static LodColumnGridMsg From(int chunkX, int chunkZ, LodColumnGrid grid)
        {
            int n = grid.Segments.Length;
            var packedY = new int[n];
            var blockId = new int[n];
            var light = new int[n];
            for (int i = 0; i < n; i++)
            {
                var s = grid.Segments[i];
                packedY[i] = (s.BottomY << 16) | s.TopY;
                blockId[i] = s.BlockId;
                light[i] = (s.BlockLight << 8) | s.SkyLight;
            }
            return new LodColumnGridMsg
            {
                ChunkX = chunkX,
                ChunkZ = chunkZ,
                Detail = grid.DetailLevel,
                ColumnsPerEdge = grid.ColumnsPerEdge,
                OriginBlockX = grid.OriginBlockX,
                OriginBlockZ = grid.OriginBlockZ,
                ColumnStart = grid.ColumnStart,
                SegPackedY = packedY,
                SegBlockId = blockId,
                SegPackedLight = light,
            };
        }

        public LodColumnGrid ToGrid()
        {
            int n = SegPackedY.Length;
            var segs = new LodSegment[n];
            for (int i = 0; i < n; i++)
            {
                int py = SegPackedY[i];
                int pl = SegPackedLight[i];
                segs[i] = new LodSegment
                {
                    BottomY = (ushort)((py >> 16) & 0xFFFF),
                    TopY = (ushort)(py & 0xFFFF),
                    BlockId = SegBlockId[i],
                    BlockLight = (byte)((pl >> 8) & 0xFF),
                    SkyLight = (byte)(pl & 0xFF),
                };
            }
            return new LodColumnGrid
            {
                DetailLevel = Detail,
                ColumnsPerEdge = ColumnsPerEdge,
                OriginBlockX = OriginBlockX,
                OriginBlockZ = OriginBlockZ,
                BlockStep = 1 << Detail,
                Segments = segs,
                ColumnStart = ColumnStart,
            };
        }
    }

    /// <summary>One region file's worth of detail-0 column grids (M2.5a).</summary>
    [ProtoContract]
    public class LodRegionData
    {
        [ProtoMember(1)] public int Version = 1;
        [ProtoMember(2)] public List<LodColumnGridMsg> Grids = new();
    }

    /// <summary>
    /// M2.5a-ii wire packet: a batch of (per-distance-downsampled) column grids
    /// sent from server to client. Sized to stay under VS's 1 MB packet cap
    /// (see <c>HorizonServerMod.MaxColumnBatchBytes</c>).
    /// </summary>
    [ProtoContract]
    public class LodColumnBatch
    {
        [ProtoMember(1)] public List<LodColumnGridMsg> Grids = new();
    }
}
