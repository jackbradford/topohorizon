using System.Collections.Generic;
using System.IO;

namespace TopoHorizon
{
    /// <summary>
    /// In-memory map of (chunkX, chunkZ) -> LodSummary, partitioned by REGION and
    /// persisted as one small binary file per region (summaries/r.RX.RZ.lodsummary).
    ///
    /// A save writes only the regions that changed since the last save (a per-region
    /// dirty bit), so an idle/static world writes NOTHING and a local edit rewrites
    /// just its region(s). This replaces the old monolithic summary.lod that rewrote
    /// all ~2.3M records on every autosave -- a ~1.6 s main-thread tick stall ("Server
    /// overloaded") that fired even when 0 chunks changed. Mirrors the dirty-region
    /// save already used by LodNodeStore / LodColumnStore.
    ///
    /// Region file format v1 (same record layout as the legacy monolithic file):
    ///   Header (16 B): 4B magic "THLD", 4B version=1, 4B recordCount, 4B reserved
    ///   Records (104 B): 4B chunkX, 4B chunkZ, 32B heights(16 x u16), 64B ids(16 x i32)
    ///
    /// MIGRATION: on first load, if no region files exist but the legacy summary.lod
    /// does, it is read in and every region marked dirty so the next save writes the
    /// region files; the monolithic file is then deleted. Backward read-compatible.
    /// </summary>
    public class LodSummaryStore
    {
        // 2^6 = 64 chunks per region edge (~4096 chunks, ~390 KB/region on portland2).
        private const int RegionShift = 6;
        private const uint Magic = 0x444C4854;  // "THLD" little-endian
        private const uint Version = 1;
        private const int RecordBytes = 4 + 4 + LodSummary.SampleCount * 2 + LodSummary.SampleCount * 4;
        private const int HeaderBytes = 16;
        private const string RegionDirName = "summaries";

        // region -> (chunkKey -> summary). Two-level so a save can iterate one region.
        private readonly Dictionary<(int RX, int RZ), Dictionary<(int X, int Z), LodSummary>> regions = new();
        private readonly HashSet<(int RX, int RZ)> dirty = new();
        private int count;

        public int Count => count;
        /// <summary>Regions changed since the last save (0 = next Save is a no-op).</summary>
        public int DirtyRegionCount => dirty.Count;
        public int RegionCount => regions.Count;

        private static (int RX, int RZ) RegionOf(int cx, int cz) => (cx >> RegionShift, cz >> RegionShift);

        public bool TryGet(int chunkX, int chunkZ, out LodSummary summary)
        {
            if (regions.TryGetValue(RegionOf(chunkX, chunkZ), out var inner))
                return inner.TryGetValue((chunkX, chunkZ), out summary);
            summary = default;
            return false;
        }

        public void Put(int chunkX, int chunkZ, LodSummary summary)
        {
            var rk = RegionOf(chunkX, chunkZ);
            if (!regions.TryGetValue(rk, out var inner)) { inner = new(); regions[rk] = inner; }
            if (!inner.ContainsKey((chunkX, chunkZ))) count++;
            inner[(chunkX, chunkZ)] = summary;
            dirty.Add(rk);
        }

        public void CopyTo(List<KeyValuePair<(int X, int Z), LodSummary>> dest)
        {
            foreach (var inner in regions.Values)
                foreach (var kvp in inner) dest.Add(kvp);
        }

        public void Load(string path)
        {
            regions.Clear();
            dirty.Clear();
            count = 0;

            string dir = Path.GetDirectoryName(path) ?? ".";
            string regionDir = Path.Combine(dir, RegionDirName);

            if (Directory.Exists(regionDir))
            {
                var files = Directory.GetFiles(regionDir, "r.*.lodsummary");
                if (files.Length > 0)
                {
                    foreach (var f in files) LoadFile(f);
                    return;  // region files are the source of truth
                }
            }

            // No region files yet -- migrate the legacy monolithic summary.lod if present.
            if (File.Exists(path))
            {
                LoadFile(path);
                foreach (var rk in regions.Keys) dirty.Add(rk);  // -> rewrite as region files on next Save
            }
        }

        /// <summary>Write the regions changed since the last save. Returns the number of
        /// region files written (0 = nothing changed, no I/O, no tick stall).</summary>
        public int Save(string path)
        {
            if (dirty.Count == 0) return 0;

            string dir = Path.GetDirectoryName(path) ?? ".";
            string regionDir = Path.Combine(dir, RegionDirName);
            Directory.CreateDirectory(regionDir);

            int written = 0;
            foreach (var rk in dirty)
            {
                if (regions.TryGetValue(rk, out var inner) && inner.Count > 0)
                {
                    SaveRegion(regionDir, rk, inner);
                    written++;
                }
            }
            dirty.Clear();

            // Migration done: the data now lives in region files; drop the legacy file.
            if (File.Exists(path)) { try { File.Delete(path); } catch { /* best-effort */ } }
            return written;
        }

        private static void SaveRegion(string regionDir, (int RX, int RZ) rk,
                                       Dictionary<(int X, int Z), LodSummary> inner)
        {
            string path = Path.Combine(regionDir, $"r.{rk.RX}.{rk.RZ}.lodsummary");
            string tmp = path + ".tmp";
            using (var fs = File.Create(tmp))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(Magic);
                bw.Write(Version);
                bw.Write((uint)inner.Count);
                bw.Write(0u);
                foreach (var kvp in inner)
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
            File.Move(tmp, path);  // atomic publish
        }

        // Reads a region file OR the legacy monolithic file (identical record layout)
        // into the partitioned map. Throws on a corrupt/short/mismatched file.
        private void LoadFile(string path)
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);

            if (fs.Length < HeaderBytes)
                throw new IOException($"LOD summary file too small ({fs.Length} B) at {path}");

            uint magic = br.ReadUInt32();
            uint version = br.ReadUInt32();
            uint cnt = br.ReadUInt32();
            br.ReadUInt32();  // reserved

            if (magic != Magic)
                throw new IOException($"Bad LOD summary magic 0x{magic:X8} (expected 0x{Magic:X8}) at {path}");
            if (version != Version)
                throw new IOException($"Unsupported LOD summary version {version} (expected {Version}) at {path}");

            long expected = HeaderBytes + (long)cnt * RecordBytes;
            if (fs.Length != expected)
                throw new IOException($"LOD summary size mismatch: have {fs.Length} B, expected {expected} B at {path}");

            for (uint i = 0; i < cnt; i++)
            {
                int cx = br.ReadInt32();
                int cz = br.ReadInt32();
                var summary = LodSummary.Empty();
                for (int s = 0; s < LodSummary.SampleCount; s++) summary.Heights[s] = br.ReadUInt16();
                for (int s = 0; s < LodSummary.SampleCount; s++) summary.SurfaceBlockIds[s] = br.ReadInt32();

                var rk = RegionOf(cx, cz);
                if (!regions.TryGetValue(rk, out var inner)) { inner = new(); regions[rk] = inner; }
                if (!inner.ContainsKey((cx, cz))) count++;
                inner[(cx, cz)] = summary;
            }
        }
    }
}
