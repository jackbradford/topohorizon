using System.Collections.Generic;
using ProtoBuf;

namespace TopoHorizon
{
    /// <summary>
    /// Server → client. Carries one or more chunk-column LOD summaries.
    /// Parallel arrays rather than List of structs because protobuf-net
    /// serializes packed primitives more compactly than nested messages.
    ///
    /// Each summary spans 16 entries (4x4 row-major) in the flat arrays
    /// at the same record index. For N chunks:
    ///   ChunkXs.Length    == N
    ///   ChunkZs.Length    == N
    ///   Heights.Length    == N * LodSummary.SampleCount  (16)
    ///   SurfaceBlocks.Length == N * LodSummary.SampleCount
    /// </summary>
    [ProtoContract]
    public class LodSummaryBatch
    {
        [ProtoMember(1)]
        public int[] ChunkXs;

        [ProtoMember(2)]
        public int[] ChunkZs;

        [ProtoMember(3)]
        public int[] Heights;          // ushort doesn't pack well; use int

        [ProtoMember(4)]
        public int[] SurfaceBlocks;

        public static LodSummaryBatch FromSummaries(
            IEnumerable<KeyValuePair<(int X, int Z), LodSummary>> entries,
            int expectedCount)
        {
            var batch = new LodSummaryBatch
            {
                ChunkXs = new int[expectedCount],
                ChunkZs = new int[expectedCount],
                Heights = new int[expectedCount * LodSummary.SampleCount],
                SurfaceBlocks = new int[expectedCount * LodSummary.SampleCount],
            };

            int i = 0;
            foreach (var entry in entries)
            {
                batch.ChunkXs[i] = entry.Key.X;
                batch.ChunkZs[i] = entry.Key.Z;
                int baseIdx = i * LodSummary.SampleCount;
                for (int s = 0; s < LodSummary.SampleCount; s++)
                {
                    batch.Heights[baseIdx + s] = entry.Value.Heights[s];
                    batch.SurfaceBlocks[baseIdx + s] = entry.Value.SurfaceBlockIds[s];
                }
                i++;
            }
            return batch;
        }

        public int Count => ChunkXs?.Length ?? 0;

        public LodSummary GetSummaryAt(int index)
        {
            var summary = LodSummary.Empty();
            int baseIdx = index * LodSummary.SampleCount;
            for (int s = 0; s < LodSummary.SampleCount; s++)
            {
                summary.Heights[s] = (ushort)Heights[baseIdx + s];
                summary.SurfaceBlockIds[s] = SurfaceBlocks[baseIdx + s];
            }
            return summary;
        }
    }
}
