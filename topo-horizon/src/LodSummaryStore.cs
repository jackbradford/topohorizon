using System.Collections.Generic;
using System.IO;

namespace TopoHorizon
{
    /// <summary>
    /// In-memory map of (chunkX, chunkZ) -> LodSummary, plus binary
    /// load/save to a single per-world file.
    ///
    /// File format v1:
    ///   Header (16 B):
    ///     4 B  magic        ASCII "THLD"
    ///     4 B  version      uint32 LE, currently 1
    ///     4 B  recordCount  uint32 LE
    ///     4 B  reserved
    ///   Records (104 B each, sorted-by-key not required):
    ///     4 B  chunkX       int32 LE
    ///     4 B  chunkZ       int32 LE
    ///    32 B  heights      16 x uint16 LE (row-major 4x4)
    ///    64 B  blockIds     16 x int32 LE (row-major 4x4)
    /// </summary>
    public class LodSummaryStore
    {
        private const uint Magic = 0x444C4854;  // "THLD" little-endian
        private const uint Version = 1;
        private const int RecordBytes = 4 + 4 + LodSummary.SampleCount * 2 + LodSummary.SampleCount * 4;
        private const int HeaderBytes = 16;

        private readonly Dictionary<(int X, int Z), LodSummary> map = new();

        public int Count => map.Count;

        public bool TryGet(int chunkX, int chunkZ, out LodSummary summary)
        {
            return map.TryGetValue((chunkX, chunkZ), out summary);
        }

        public void Put(int chunkX, int chunkZ, LodSummary summary)
        {
            map[(chunkX, chunkZ)] = summary;
        }

        public void CopyTo(List<KeyValuePair<(int X, int Z), LodSummary>> dest)
        {
            foreach (var kvp in map) dest.Add(kvp);
        }

        public void Load(string path)
        {
            map.Clear();
            if (!File.Exists(path)) return;

            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);

            if (fs.Length < HeaderBytes)
            {
                throw new IOException($"LOD file too small ({fs.Length} B) at {path}");
            }
            uint magic = br.ReadUInt32();
            uint version = br.ReadUInt32();
            uint count = br.ReadUInt32();
            br.ReadUInt32();  // reserved

            if (magic != Magic)
            {
                throw new IOException($"Bad LOD file magic 0x{magic:X8} (expected 0x{Magic:X8}) at {path}");
            }
            if (version != Version)
            {
                throw new IOException($"Unsupported LOD file version {version} (expected {Version}) at {path}");
            }

            long expected = HeaderBytes + (long)count * RecordBytes;
            if (fs.Length != expected)
            {
                throw new IOException($"LOD file size mismatch: have {fs.Length} B, expected {expected} B at {path}");
            }

            for (uint i = 0; i < count; i++)
            {
                int cx = br.ReadInt32();
                int cz = br.ReadInt32();
                var summary = LodSummary.Empty();
                for (int s = 0; s < LodSummary.SampleCount; s++) summary.Heights[s] = br.ReadUInt16();
                for (int s = 0; s < LodSummary.SampleCount; s++) summary.SurfaceBlockIds[s] = br.ReadInt32();
                map[(cx, cz)] = summary;
            }
        }

        public void Save(string path)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmp = path + ".tmp";
            using (var fs = File.Create(tmp))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(Magic);
                bw.Write(Version);
                bw.Write((uint)map.Count);
                bw.Write(0u);

                foreach (var kvp in map)
                {
                    bw.Write(kvp.Key.X);
                    bw.Write(kvp.Key.Z);
                    for (int s = 0; s < LodSummary.SampleCount; s++) bw.Write(kvp.Value.Heights[s]);
                    for (int s = 0; s < LodSummary.SampleCount; s++) bw.Write(kvp.Value.SurfaceBlockIds[s]);
                }
                bw.Flush();
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
    }
}
