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
    ///
    /// **R24 distant-grain fields** (members 11-12, optional/back-compat): the
    /// anti-aliased surface appearance for folded levels. <c>SegBlockId2</c> is the
    /// 2nd-most-common contributing block id per segment; <c>SegMix</c> packs
    /// <c>(MixWeight &lt;&lt; 8) | TopFrac</c>. Old files lack these arrays (null) and
    /// decode to MixWeight/TopFrac 0 = today's behaviour (pure colour, integer top),
    /// so a not-yet-rebuilt pyramid still renders. Colour is still resolved on the
    /// CLIENT from the ids (id-mix), so no colour is baked here.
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
        [ProtoMember(11)] public int[] SegBlockId2;   // R24: null on pre-R24 files
        [ProtoMember(12)] public int[] SegMix;        // R24: (MixWeight << 8) | TopFrac; null on pre-R24 files

        public static LodColumnGridMsg From(int chunkX, int chunkZ, LodColumnGrid grid)
        {
            int n = grid.Segments.Length;
            var packedY = new int[n];
            var blockId = new int[n];
            var light = new int[n];
            var blockId2 = new int[n];
            var mix = new int[n];
            bool anyMix = false;
            for (int i = 0; i < n; i++)
            {
                var s = grid.Segments[i];
                packedY[i] = (s.BottomY << 16) | s.TopY;
                blockId[i] = s.BlockId;
                light[i] = (s.BlockLight << 8) | s.SkyLight;
                blockId2[i] = s.BlockId2;
                mix[i] = (s.MixWeight << 8) | s.TopFrac;
                if (mix[i] != 0) anyMix = true;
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
                // Omit the grain arrays entirely when nothing is set (level-0 grids),
                // so they cost zero bytes and stay byte-identical to pre-R24 output.
                SegBlockId2 = anyMix ? blockId2 : null,
                SegMix = anyMix ? mix : null,
            };
        }

        public LodColumnGrid ToGrid()
        {
            // protobuf-net round-trips a zero-length packed array as null, so a
            // zero-segment grid (an empty far-edge node beyond the world data)
            // deserializes with SegPackedY/SegBlockId/SegPackedLight == null.
            // Treat null as zero segments; the loop below then never indexes them.
            int n = SegPackedY?.Length ?? 0;
            var segs = new LodSegment[n];
            bool hasMix = SegBlockId2 != null && SegMix != null;
            for (int i = 0; i < n; i++)
            {
                int py = SegPackedY[i];
                int pl = SegPackedLight[i];
                int mx = hasMix ? SegMix[i] : 0;
                segs[i] = new LodSegment
                {
                    BottomY = (ushort)((py >> 16) & 0xFFFF),
                    TopY = (ushort)(py & 0xFFFF),
                    BlockId = SegBlockId[i],
                    BlockLight = (byte)((pl >> 8) & 0xFF),
                    SkyLight = (byte)(pl & 0xFF),
                    BlockId2 = hasMix ? SegBlockId2[i] : 0,
                    MixWeight = (byte)((mx >> 8) & 0xFF),
                    TopFrac = (byte)(mx & 0xFF),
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
