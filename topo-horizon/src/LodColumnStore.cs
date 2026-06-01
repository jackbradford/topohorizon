using System.Collections.Generic;
using System.IO;
using ProtoBuf;

namespace TopoHorizon
{
    /// <summary>
    /// M2.5a server store for detail-0 voxel column grids — the source of
    /// truth. Unlike M1's all-in-memory summary store, detail-0 columns are
    /// GB-scale across a full LOD ring, so this **pages by region**: chunks are
    /// grouped into 16×16-chunk regions, only an LRU set of regions is resident
    /// in RAM, and regions load/save from per-region files on demand. Coarse
    /// levels are never stored here (derived on send — see architecture §2).
    /// </summary>
    public class LodColumnStore
    {
        private const int RegionShift = 4;            // 16 chunks per region edge
        // Bumped 24 → 64 for M2.5a-ii. The streaming push iterates pending
        // chunks in distance order, which spans many regions per tick (a
        // 60 k-chunk ring covers ~230 regions); with 24 resident the LRU
        // thrashed and pushed 2 s ticks. 64 keeps the working set comfortably
        // larger than what one drain tick can touch.
        private const int MaxResidentRegions = 64;

        private sealed class Region
        {
            public readonly Dictionary<(int X, int Z), LodColumnGrid> Grids = new();
            public bool Dirty;
            public LinkedListNode<(int RX, int RZ)> LruNode;
        }

        private readonly Dictionary<(int RX, int RZ), Region> resident = new();
        private readonly LinkedList<(int RX, int RZ)> lru = new();  // front = most recent
        // In-memory presence index of every stored chunk key, independent of
        // what's resident — so Has() is O(1) without paging a region from disk.
        // The ring rescan calls Has() ~260k times/scan, which would thrash the
        // disk otherwise. Persisted to present.idx; drift self-heals (a missing
        // key just gets re-peeked).
        private readonly HashSet<(int X, int Z)> present = new();
        private string baseDir;

        public void Init(string dir)
        {
            baseDir = dir;
            Directory.CreateDirectory(baseDir);
            LoadPresence();
        }

        private static (int RX, int RZ) RegionOf(int cx, int cz)
            => (cx >> RegionShift, cz >> RegionShift);

        private string RegionPath(int rx, int rz)
            => Path.Combine(baseDir, $"r.{rx}.{rz}.lodcol");

        public bool TryGet(int cx, int cz, out LodColumnGrid grid)
        {
            var rk = RegionOf(cx, cz);
            var region = GetRegion(rk, create: false);
            if (region != null && region.Grids.TryGetValue((cx, cz), out grid)) return true;
            grid = null;
            return false;
        }

        /// <summary>O(1) presence check (in-memory index, no disk paging).</summary>
        public bool Has(int cx, int cz) => present.Contains((cx, cz));

        public void Put(int cx, int cz, LodColumnGrid grid)
        {
            var rk = RegionOf(cx, cz);
            var region = GetRegion(rk, create: true);
            region.Grids[(cx, cz)] = grid;
            region.Dirty = true;
            present.Add((cx, cz));
        }

        private Region GetRegion((int RX, int RZ) rk, bool create)
        {
            if (resident.TryGetValue(rk, out var r)) { Touch(rk, r); return r; }

            r = LoadRegion(rk);
            if (r == null)
            {
                if (!create) return null;
                r = new Region();
            }
            resident[rk] = r;
            r.LruNode = lru.AddFirst(rk);
            EvictIfNeeded();
            return r;
        }

        private void Touch((int RX, int RZ) rk, Region r)
        {
            lru.Remove(r.LruNode);
            r.LruNode = lru.AddFirst(rk);
        }

        private void EvictIfNeeded()
        {
            while (resident.Count > MaxResidentRegions)
            {
                var rk = lru.Last.Value;
                lru.RemoveLast();
                if (resident.Remove(rk, out var r) && r.Dirty) SaveRegion(rk, r);
            }
        }

        private Region LoadRegion((int RX, int RZ) rk)
        {
            string path = RegionPath(rk.RX, rk.RZ);
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            var data = Serializer.Deserialize<LodRegionData>(fs);
            var r = new Region();
            foreach (var m in data.Grids) r.Grids[(m.ChunkX, m.ChunkZ)] = m.ToGrid();
            return r;
        }

        private void SaveRegion((int RX, int RZ) rk, Region r)
        {
            var data = new LodRegionData();
            foreach (var kv in r.Grids)
                data.Grids.Add(LodColumnGridMsg.From(kv.Key.X, kv.Key.Z, kv.Value));

            string path = RegionPath(rk.RX, rk.RZ);
            string tmp = path + ".tmp";
            using (var fs = File.Create(tmp)) Serializer.Serialize(fs, data);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
            r.Dirty = false;
        }

        /// <summary>Persist all dirty resident regions + the presence index.</summary>
        public void SaveAll()
        {
            foreach (var kv in resident)
                if (kv.Value.Dirty) SaveRegion(kv.Key, kv.Value);
            SavePresence();
        }

        private string PresencePath() => Path.Combine(baseDir, "present.idx");

        private void LoadPresence()
        {
            present.Clear();
            string path = PresencePath();
            if (!File.Exists(path)) return;
            using var br = new BinaryReader(File.OpenRead(path));
            int n = br.ReadInt32();
            for (int i = 0; i < n; i++)
                present.Add((br.ReadInt32(), br.ReadInt32()));
        }

        private void SavePresence()
        {
            string path = PresencePath();
            string tmp = path + ".tmp";
            using (var bw = new BinaryWriter(File.Create(tmp)))
            {
                bw.Write(present.Count);
                foreach (var k in present) { bw.Write(k.X); bw.Write(k.Z); }
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        /// <summary>Total stored chunks (across all regions, resident or not).</summary>
        public int PresentCount => present.Count;

        /// <summary>Count of chunk grids currently resident (not the on-disk total).</summary>
        public int ResidentChunkCount
        {
            get
            {
                int n = 0;
                foreach (var kv in resident) n += kv.Value.Grids.Count;
                return n;
            }
        }

        public int ResidentRegionCount => resident.Count;
    }
}
